using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using PhantomWin.Contracts.Identity;

namespace PhantomWin.Core.Identity;

public sealed record ExecutableTrustDecision(
    bool IsTrusted,
    string NormalizedPath,
    string? SignerSubject,
    string Reason,
    string? FileSha256 = null);

/// <summary>
/// 受管浏览器可执行文件可信边界校验器：
/// 1. 使用只读共享句柄与 GetFinalPathNameByHandleW 解析真实物理路径（穿透目录联接与符号链接），拒绝 UNC、临时与下载目录；
/// 2. 在仅命中 ExeName 策略规则时强制约束处于正规安装目录；
/// 3. 将同一只读钉扎句柄传给 Windows <c>WinVerifyTrust</c> 校验完整 Authenticode 签名链（含吊销/非测试证书校验）并精确比对 X509 RDN。
/// </summary>
public static partial class ExecutableTrustValidator
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdCacheOnlyUrlRetrieval = 0x00001000;

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private sealed record BrowserIdentityRule(
        string[] ApprovedPublishers,
        string[] AllowedOriginalFilenames,
        string[] AllowedProductNames);

    private static readonly Dictionary<string, BrowserIdentityRule> ApprovedBrowserRulesByExe = new(StringComparer.OrdinalIgnoreCase)
    {
        ["msedge.exe"] = new(["Microsoft Corporation"], ["msedge.exe"], ["Microsoft Edge"]),
        ["chrome.exe"] = new(["Google LLC", "Google Inc"], ["chrome.exe"], ["Google Chrome"]),
        ["chromium.exe"] = new(["Google LLC", "Google Inc", "The Chromium Authors", "Microsoft Corporation"], ["chromium.exe", "chrome.exe"], ["Chromium"]),
        ["brave.exe"] = new(["Brave Software, Inc.", "Brave Software"], ["brave.exe"], ["Brave", "Brave Browser"]),
        ["opera.exe"] = new(["Opera Software AS", "Opera Norway AS", "Opera Software", "Opera Norway"], ["opera.exe", "browser.exe"], ["Opera", "Opera Browser", "Opera GX"]),
        ["vivaldi.exe"] = new(["Vivaldi Technologies AS", "Vivaldi Technologies"], ["vivaldi.exe"], ["Vivaldi"]),
        ["arc.exe"] = new(["The Browser Company of New York Inc.", "The Browser Company"], ["arc.exe"], ["Arc"])
    };

    /// <summary>受信任签名规则表覆盖的托管浏览器可执行文件名集合（用于架构一致性校验）。</summary>
    public static IReadOnlyCollection<string> ApprovedManagedBrowserExeNames => ApprovedBrowserRulesByExe.Keys;

    /// <summary>
    /// 按固定优先级返回 Windows 标准安装目录下的受管 Chromium 族浏览器候选路径（Edge → Chrome → Brave → Opera → Vivaldi → Chromium）。
    /// 自动过滤空根目录与非完全限定路径，供 Host 预检与 Chromium 启动器共用。
    /// </summary>
    public static string[] GetDefaultManagedBrowserCandidatePaths()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var candidates = new List<string>(14);
        AddIfRooted(candidates, pf86, "Microsoft", "Edge", "Application", "msedge.exe");
        AddIfRooted(candidates, pf, "Microsoft", "Edge", "Application", "msedge.exe");
        AddIfRooted(candidates, localAppData, "Microsoft", "Edge", "Application", "msedge.exe");
        AddIfRooted(candidates, pf, "Google", "Chrome", "Application", "chrome.exe");
        AddIfRooted(candidates, pf86, "Google", "Chrome", "Application", "chrome.exe");
        AddIfRooted(candidates, localAppData, "Google", "Chrome", "Application", "chrome.exe");
        AddIfRooted(candidates, pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
        AddIfRooted(candidates, pf86, "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
        AddIfRooted(candidates, localAppData, "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
        AddIfRooted(candidates, localAppData, "Programs", "Opera", "opera.exe");
        AddIfRooted(candidates, pf, "Opera", "opera.exe");
        AddIfRooted(candidates, localAppData, "Vivaldi", "Application", "vivaldi.exe");
        AddIfRooted(candidates, pf, "Vivaldi", "Application", "vivaldi.exe");
        AddIfRooted(candidates, localAppData, "Chromium", "Application", "chromium.exe");
        return candidates.ToArray();

        static void AddIfRooted(List<string> list, string root, params string[] segments)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                return;
            }

            string combined = root;
            for (int i = 0; i < segments.Length; i++)
            {
                combined = Path.Combine(combined, segments[i]);
            }

            if (Path.IsPathFullyQualified(combined))
            {
                list.Add(combined);
            }
        }
    }

    /// <summary>
    /// 按权威候选顺序探测本机已安装且通过物理路径穿透与托管浏览器白名单校验的首个默认浏览器路径。
    /// </summary>
    public static bool TryResolveDefaultManagedBrowserExecutablePath(out string resolvedPath)
    {
        foreach (string candidate in GetDefaultManagedBrowserCandidatePaths())
        {
            if (File.Exists(candidate) &&
                TryResolvePhysicalPath(candidate, out string physicalCandidate, out _) &&
                BrowserCatalog.IsManagedChromiumBrowserExe(physicalCandidate))
            {
                resolvedPath = physicalCandidate;
                return true;
            }
        }

        resolvedPath = string.Empty;
        return false;
    }

    public static ExecutableTrustDecision ValidateManagedBrowserExecutable(
        string? executablePath,
        bool requireStandardInstallLocation = true)
    {
        ExecutableTrustDecision decision = ValidateAndPinManagedBrowserExecutable(
            executablePath,
            requireStandardInstallLocation,
            out SafeFileHandle? pinnedHandle);
        pinnedHandle?.Dispose();
        return decision;
    }

    public static bool TryResolvePhysicalPath(
        string? executablePath,
        out string physicalPath,
        out string failureReason)
    {
        bool ok = TryOpenAndResolvePhysicalPath(
            executablePath,
            out physicalPath,
            out SafeFileHandle? pinnedHandle,
            out failureReason);
        pinnedHandle?.Dispose();
        return ok;
    }

    public static ExecutableTrustDecision ValidateAndPinManagedBrowserExecutable(
        string? executablePath,
        bool requireStandardInstallLocation,
        out SafeFileHandle? pinnedHandle)
    {
        pinnedHandle = null;

        if (!TryOpenAndResolvePhysicalPath(
                executablePath,
                out string effectivePath,
                out SafeFileHandle? openedHandle,
                out string pathError))
        {
            openedHandle?.Dispose();
            return new ExecutableTrustDecision(false, effectivePath, null, pathError);
        }

        try
        {
            string exeName = Path.GetFileName(effectivePath);
            if (requireStandardInstallLocation && !IsUnderTrustedBrowserInstallDirectory(effectivePath, exeName))
            {
                return new ExecutableTrustDecision(
                    false,
                    effectivePath,
                    null,
                    $"策略仅匹配 ExeName 时要求浏览器位于受信任的标准官方安装目录: {effectivePath}");
            }

            if (!VerifyAuthenticodeAndExtractSigner(
                    effectivePath,
                    openedHandle!,
                    out string? subject,
                    out string? signerCn,
                    out string? signerOrg,
                    out string? verifyErr))
            {
                return new ExecutableTrustDecision(
                    false,
                    effectivePath,
                    subject,
                    verifyErr ?? $"可执行文件未通过 Windows Authenticode 数字签名校验: {effectivePath}");
            }

            if (!ApprovedBrowserRulesByExe.TryGetValue(exeName, out BrowserIdentityRule? rule))
            {
                return new ExecutableTrustDecision(
                    false,
                    effectivePath,
                    subject,
                    $"不支持的托管浏览器可执行文件名或缺少已知发布者白名单: {exeName}");
            }

            bool matchesPublisher =
                (!string.IsNullOrWhiteSpace(signerCn) &&
                 rule.ApprovedPublishers.Any(allowed => string.Equals(signerCn, allowed, StringComparison.OrdinalIgnoreCase))) ||
                (!string.IsNullOrWhiteSpace(signerOrg) &&
                 rule.ApprovedPublishers.Any(allowed => string.Equals(signerOrg, allowed, StringComparison.OrdinalIgnoreCase)));

            if (!matchesPublisher)
            {
                return new ExecutableTrustDecision(
                    false,
                    effectivePath,
                    subject,
                    $"可执行文件发布者 '{subject ?? "<unknown>"}' (CN='{signerCn}', O='{signerOrg}') 与预期浏览器 '{exeName}' 官方发布者 RDN 不匹配。");
            }

            if (!VerifyFileVersionInfoMatchesBrowser(effectivePath, rule, out string? versionErr))
            {
                return new ExecutableTrustDecision(
                    false,
                    effectivePath,
                    subject,
                    versionErr ?? $"可执行文件版本资源与预期浏览器产品身份不匹配: {exeName}");
            }

            string fileSha256 = ComputeFileSha256Hex(openedHandle!);
            pinnedHandle = openedHandle;
            openedHandle = null;
            return new ExecutableTrustDecision(true, effectivePath, subject, "已验证受信任官方浏览器签名、产品身份、物理路径与只读钉扎句柄。", fileSha256);
        }
        finally
        {
            openedHandle?.Dispose();
        }
    }

    private static bool TryOpenAndResolvePhysicalPath(
        string? executablePath,
        out string physicalPath,
        out SafeFileHandle? pinnedHandle,
        out string failureReason)
    {
        physicalPath = string.Empty;
        pinnedHandle = null;
        failureReason = string.Empty;

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            failureReason = "浏览器可执行文件路径不能为空。";
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(executablePath.Trim());
        }
        catch (Exception ex)
        {
            failureReason = $"浏览器路径无效: {ex.Message}";
            return false;
        }

        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            physicalPath = normalized;
            failureReason = "禁止通过 UNC 网络路径启动托管浏览器。";
            return false;
        }

        if (!File.Exists(normalized))
        {
            physicalPath = normalized;
            failureReason = $"找不到指定的浏览器可执行文件: {normalized}";
            return false;
        }

        if (IsForbiddenStagingOrTempPath(normalized))
        {
            physicalPath = normalized;
            failureReason = $"禁止从临时目录或下载目录启动浏览器可执行文件: {normalized}";
            return false;
        }

        try
        {
            if ((File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0)
            {
                physicalPath = normalized;
                failureReason = $"禁止通过符号链接或重解析点文件启动托管浏览器: {normalized}";
                return false;
            }
        }
        catch (Exception ex)
        {
            physicalPath = normalized;
            failureReason = $"读取浏览器可执行文件属性失败: {ex.Message}";
            return false;
        }

        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(normalized, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.None);
        }
        catch (Exception ex)
        {
            physicalPath = normalized;
            failureReason = $"无法以只读共享锁定模式打开浏览器可执行文件: {ex.Message}";
            return false;
        }

        try
        {
            if (!TryGetFinalDosPathByHandle(handle, out string resolvedDosPath, out string resolveErr))
            {
                physicalPath = normalized;
                failureReason = resolveErr;
                return false;
            }

            if (IsForbiddenStagingOrTempPath(resolvedDosPath))
            {
                physicalPath = resolvedDosPath;
                failureReason = $"物理目标路径位于禁止的临时或下载目录（可能通过目录联接绕过）: {resolvedDosPath}";
                return false;
            }

            if (!File.Exists(resolvedDosPath))
            {
                physicalPath = resolvedDosPath;
                failureReason = $"解析后的物理可执行文件不存在: {resolvedDosPath}";
                return false;
            }

            physicalPath = resolvedDosPath;
            pinnedHandle = handle;
            handle = null!;
            return true;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static unsafe bool TryGetFinalDosPathByHandle(
        SafeFileHandle handle,
        out string dosPath,
        out string failureReason)
    {
        dosPath = string.Empty;
        failureReason = string.Empty;

        const uint flags = 0x0; // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS

        char[] buffer = new char[1024];
        bool addedRef = false;
        handle.DangerousAddRef(ref addedRef);
        try
        {
            while (true)
            {
                fixed (char* pBuf = buffer)
                {
                    uint len = GetFinalPathNameByHandleW(handle.DangerousGetHandle(), pBuf, (uint)buffer.Length, flags);
                if (len == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    failureReason = $"GetFinalPathNameByHandleW 解析物理路径失败 (Win32Error={err})。";
                    return false;
                }

                if (len >= buffer.Length)
                {
                    if (len > 32_768)
                    {
                        failureReason = "浏览器物理路径过长，拒绝继续验证。";
                        return false;
                    }

                    buffer = new char[checked((int)len + 1)];
                    continue;
                }

                string raw = new(buffer, 0, checked((int)len));
                if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    failureReason = "禁止通过 UNC 网络共享物理路径启动托管浏览器。";
                    return false;
                }

                if (raw.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                    raw.Length >= 7 &&
                    char.IsLetter(raw[4]) &&
                    raw[5] == ':')
                {
                    dosPath = Path.GetFullPath(raw[4..]);
                    return true;
                }

                if (raw.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    failureReason = "禁止通过非本地 DOS 盘符路径启动托管浏览器。";
                    return false;
                }

                dosPath = Path.GetFullPath(raw);
                return true;
            }
        }
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(
        nint hFile,
        char* lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    public static bool IsUnderTrustedBrowserInstallDirectory(string fullPath, string exeName)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(exeName))
        {
            return false;
        }

        string normalized = Path.GetFullPath(fullPath);
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        ];

        string[][] allowedSubPaths = exeName.ToLowerInvariant() switch
        {
            "msedge.exe" =>
            [
                ["Microsoft", "Edge", "Application", "msedge.exe"],
                ["Microsoft", "Edge Beta", "Application", "msedge.exe"],
                ["Microsoft", "Edge Dev", "Application", "msedge.exe"],
                ["Microsoft", "Edge SxS", "Application", "msedge.exe"]
            ],
            "chrome.exe" =>
            [
                ["Google", "Chrome", "Application", "chrome.exe"],
                ["Google", "Chrome Beta", "Application", "chrome.exe"],
                ["Google", "Chrome Dev", "Application", "chrome.exe"],
                ["Google", "Chrome SxS", "Application", "chrome.exe"]
            ],
            "chromium.exe" =>
            [
                ["Chromium", "Application", "chromium.exe"]
            ],
            "brave.exe" =>
            [
                ["BraveSoftware", "Brave-Browser", "Application", "brave.exe"]
            ],
            "opera.exe" =>
            [
                ["Programs", "Opera", "opera.exe"],
                ["Programs", "Opera GX", "opera.exe"],
                ["Opera", "opera.exe"]
            ],
            "vivaldi.exe" =>
            [
                ["Vivaldi", "Application", "vivaldi.exe"]
            ],
            "arc.exe" =>
            [
                ["Programs", "Arc", "Arc.exe"]
            ],
            _ => []
        };

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            foreach (string[] segments in allowedSubPaths)
            {
                string expected = Path.GetFullPath(Path.Combine([root, .. segments]));
                if (string.Equals(normalized, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsForbiddenStagingOrTempPath(string fullPath)
    {
        string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalized = Path.GetFullPath(fullPath);

        if (normalized.StartsWith(tempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalized.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\Downloads\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static unsafe bool VerifyAuthenticodeAndExtractSigner(
        string filePath,
        SafeFileHandle pinnedHandle,
        out string? subject,
        out string? signerCn,
        out string? signerOrg,
        out string? failureReason)
    {
        subject = null;
        signerCn = null;
        signerOrg = null;
        failureReason = null;

        Guid actionGuid = WinTrustActionGenericVerifyV2;
        fixed (char* pFilePath = filePath)
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = pFilePath,
                hFile = pinnedHandle.DangerousGetHandle(),
                pgKnownSubject = nint.Zero
            };

            var winTrustData = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeWholeChain,
                dwUnionChoice = WtdChoiceFile,
                pFile = &fileInfo,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = WtdCacheOnlyUrlRetrieval
            };

            try
            {
                int status = WinVerifyTrust(nint.Zero, ref actionGuid, ref winTrustData);
                GC.KeepAlive(pinnedHandle);
                if (status != 0)
                {
                    failureReason = $"WinVerifyTrust 校验失败 (0x{unchecked((uint)status):X8}): {new Win32Exception(status).Message}";
                    return false;
                }

                if (winTrustData.hWVTStateData == nint.Zero)
                {
                    failureReason = "WinVerifyTrust 未返回签名状态数据。";
                    return false;
                }

                nint provData = WTHelperProvDataFromStateData(winTrustData.hWVTStateData);
                nint signer = provData != nint.Zero ? WTHelperGetProvSignerFromChain(provData, 0, 0, 0) : nint.Zero;
                nint provCert = signer != nint.Zero ? WTHelperGetProvCertFromChain(signer, 0) : nint.Zero;
                if (provCert == nint.Zero)
                {
                    failureReason = "WinVerifyTrust 未返回签名者证书链。";
                    return false;
                }

                var certEntry = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(provCert);
                if (certEntry.fTestCert != 0 || certEntry.fSelfSigned != 0 || certEntry.dwRevokedReason != 0)
                {
                    failureReason = "拒绝测试证书、自签名证书或已吊销签名证书。";
                    return false;
                }

                if (certEntry.pCert == nint.Zero)
                {
                    failureReason = "签名证书上下文为空。";
                    return false;
                }

                var certCtx = Marshal.PtrToStructure<CERT_CONTEXT>(certEntry.pCert);
                if (certCtx.pbCertEncoded == nint.Zero || certCtx.cbCertEncoded <= 0)
                {
                    failureReason = "签名证书 DER 字节内容为空。";
                    return false;
                }

                byte[] der = new byte[certCtx.cbCertEncoded];
                Marshal.Copy(certCtx.pbCertEncoded, der, 0, certCtx.cbCertEncoded);
                using var x509 = X509CertificateLoader.LoadCertificate(der);
                subject = x509.Subject;
                if (!TryExtractExactRdnIdentity(x509.SubjectName, out signerCn, out signerOrg))
                {
                    failureReason = "签名证书 Subject 包含多值或重复的 CN/O RDN 属性，按 fail-closed 拒绝。";
                    return false;
                }

                return true;
            }
            finally
            {
                if (winTrustData.hWVTStateData != nint.Zero)
                {
                    winTrustData.dwStateAction = WtdStateActionClose;
                    _ = WinVerifyTrust(nint.Zero, ref actionGuid, ref winTrustData);
                }
            }
        }
    }

    internal static void ExtractExactRdnIdentity(X500DistinguishedName subjectName, out string? commonName, out string? organization)
    {
        if (!TryExtractExactRdnIdentity(subjectName, out commonName, out organization))
        {
            commonName = null;
            organization = null;
        }
    }

    internal static bool TryExtractExactRdnIdentity(X500DistinguishedName subjectName, out string? commonName, out string? organization)
    {
        commonName = null;
        organization = null;
        int cnCount = 0;
        int orgCount = 0;

        foreach (X500RelativeDistinguishedName rdn in subjectName.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements)
            {
                commonName = null;
                organization = null;
                return false;
            }

            string oid = rdn.GetSingleElementType().Value ?? string.Empty;
            string? value = rdn.GetSingleElementValue();
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (string.Equals(oid, "2.5.4.3", StringComparison.Ordinal))
            {
                cnCount++;
                if (cnCount > 1)
                {
                    commonName = null;
                    organization = null;
                    return false;
                }

                commonName = value.Trim();
            }
            else if (string.Equals(oid, "2.5.4.10", StringComparison.Ordinal))
            {
                orgCount++;
                if (orgCount > 1)
                {
                    commonName = null;
                    organization = null;
                    return false;
                }

                organization = value.Trim();
            }
        }

        return true;
    }

    private static bool VerifyFileVersionInfoMatchesBrowser(
        string physicalPath,
        BrowserIdentityRule rule,
        out string? error)
    {
        error = null;
        FileVersionInfo info;
        try
        {
            info = FileVersionInfo.GetVersionInfo(physicalPath);
        }
        catch (Exception ex)
        {
            error = $"无法读取浏览器 PE 版本资源: {ex.Message}";
            return false;
        }

        string originalFilename = (info.OriginalFilename ?? string.Empty).Trim();
        string productName = (info.ProductName ?? string.Empty).Trim();

        bool originalMatch = !string.IsNullOrEmpty(originalFilename) &&
                             rule.AllowedOriginalFilenames.Any(f => string.Equals(originalFilename, f, StringComparison.OrdinalIgnoreCase));
        bool productMatch = !string.IsNullOrEmpty(productName) &&
                            rule.AllowedProductNames.Any(p => string.Equals(productName, p, StringComparison.OrdinalIgnoreCase));

        if (!originalMatch || !productMatch)
        {
            error = $"PE 版本资源绑定校验失败 (OriginalFilename='{originalFilename}', ProductName='{productName}') 与受信任浏览器不匹配。";
            return false;
        }

        return true;
    }

    internal static string ComputeFileSha256Hex(SafeFileHandle handle)
    {
        using var nonOwningHandle = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
        using var fs = new FileStream(nonOwningHandle, FileAccess.Read, bufferSize: 65536, isAsync: false);
        fs.Position = 0;
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexStringLower(hash);
    }

    [LibraryImport("wintrust.dll", SetLastError = true)]
    private static unsafe partial int WinVerifyTrust(nint hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperProvDataFromStateData(nint hStateData);

    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperGetProvSignerFromChain(nint pProvData, uint idxSigner, int fCounterSigner, uint idxCounterSigner);

    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperGetProvCertFromChain(nint pSgnr, uint idxCert);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public char* pcwszFilePath;
        public nint hFile;
        public nint pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WINTRUST_DATA
    {
        public uint cbStruct;
        public nint pPolicyCallbackData;
        public nint pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public WINTRUST_FILE_INFO* pFile;
        public uint dwStateAction;
        public nint hWVTStateData;
        public nint pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public nint pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public nint pCert;
        public int fCommercial;
        public int fTrustedRoot;
        public int fSelfSigned;
        public int fTestCert;
        public uint dwRevokedReason;
        public uint dwConfidence;
        public uint dwError;
        public nint pTrustListContext;
        public int fTrustListSignerCert;
        public nint pCtlContext;
        public uint dwCtlError;
        public int fIsCyclic;
        public nint pChainElement;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CERT_CONTEXT
    {
        public uint dwCertEncodingType;
        public nint pbCertEncoded;
        public int cbCertEncoded;
        public nint pCertInfo;
        public nint hCertStore;
    }
}
