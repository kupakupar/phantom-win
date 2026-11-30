using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using PhantomWin.Policy;

namespace PhantomWin.Host.Tools;

internal sealed record ResolvedLaunchTarget(
    string FilePath,
    string? EffectiveArguments,
    IReadOnlyList<string> ExpectedExeNames,
    string? UnderlyingTargetPath = null);

/// <summary>
/// 桌面应用启动目标解析器：承载软件别名映射、App Paths/PATH/注册表查找、
/// .lnk COM IShellLinkW 与 .url 协议解析、高危脚本/解释器阻断及新窗口归属匹配。
/// </summary>
internal static class ShortcutAndLaunchTargetResolver
{
    internal static WindowSummary? MatchWindowForLaunch(
        IReadOnlyList<WindowSummary> currentWindows,
        HashSet<string>? existingWindowRefs,
        int launchedPid,
        long launchedStartTicks,
        IReadOnlyList<string> expectedExeNames,
        string? windowFilter,
        Func<WindowRef, WindowIdentity?>? resolveWindowIdentity = null)
    {
        string? trimmedFilter = string.IsNullOrWhiteSpace(windowFilter) ? null : windowFilter.Trim();

        foreach (WindowSummary win in currentWindows)
        {
            if (existingWindowRefs is not null && existingWindowRefs.Contains(win.WindowRef.Value))
            {
                continue;
            }

            // A-8：windowFilter 一旦提供即作为必要条件（AND），不匹配的窗口严禁借由 PID 或 exe 名绕过。
            if (trimmedFilter is not null)
            {
                bool matchesFilter =
                    win.ExeName.Contains(trimmedFilter, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(win.Title) && win.Title.Contains(trimmedFilter, StringComparison.OrdinalIgnoreCase));
                if (!matchesFilter)
                {
                    continue;
                }
            }

            if (launchedPid > 0 &&
                resolveWindowIdentity is not null &&
                resolveWindowIdentity(win.WindowRef) is { } id &&
                (id.Pid == launchedPid ||
                 (id.ContentPid > 0 && id.ContentPid == launchedPid) ||
                 WindowIdentityResolver.IsSameOrDescendantProcess(launchedPid, launchedStartTicks, id.Pid)))
            {
                return win;
            }

            foreach (string expectedExe in expectedExeNames)
            {
                if (string.Equals(win.ExeName, expectedExe, StringComparison.OrdinalIgnoreCase))
                {
                    return win;
                }
            }

            // 仅当调用方显式指定了 windowFilter（且无 PID / 预期 exe 名可校验）时，按过滤词命中绑定。
            if (trimmedFilter is not null && launchedPid <= 0 && expectedExeNames.Count == 0)
            {
                return win;
            }
        }

        return null;
    }

    internal static ResolvedLaunchTarget ResolveAppLaunchTarget(string rawTarget, string? explicitArgs)
    {
        string lower = rawTarget.ToLowerInvariant();
        string? effectiveArgs = string.IsNullOrWhiteSpace(explicitArgs) ? null : explicitArgs.Trim();

        // 1. 直接存在的绝对或相对路径（支持 .exe / .lnk / .url / .xlsx / .docx 等）
        if (File.Exists(rawTarget))
        {
            string full = Path.GetFullPath(rawTarget);
            string ext = Path.GetExtension(full);
            bool isExe = string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase);
            var expected = new List<string>();
            string? underlyingTarget = null;
            if (isExe)
            {
                string fn = Path.GetFileName(full);
                expected.Add(fn);
                AddRelatedAppExeNames(fn, expected);
            }
            else if (string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase))
            {
                underlyingTarget = TryResolveLnkTargetPath(full);
                if (!string.IsNullOrWhiteSpace(underlyingTarget))
                {
                    string targetFn = Path.GetFileName(underlyingTarget);
                    if (!string.IsNullOrWhiteSpace(targetFn) && targetFn.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        expected.Add(targetFn);
                        AddRelatedAppExeNames(targetFn, expected);
                    }
                }
            }
            else if (string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase))
            {
                underlyingTarget = TryResolveUrlProtocolTargetPath(full);
                if (!string.IsNullOrWhiteSpace(underlyingTarget))
                {
                    string targetFn = Path.GetFileName(underlyingTarget);
                    if (!string.IsNullOrWhiteSpace(targetFn) && targetFn.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        expected.Add(targetFn);
                        AddRelatedAppExeNames(targetFn, expected);
                    }
                }
            }

            return new ResolvedLaunchTarget(full, effectiveArgs, expected, underlyingTarget);
        }

        // 2. 常见中文/英文桌面软件别名快速解析
        if (lower is "wps excel" or "wps表格" or "wps 表格" or "wps spreadsheets" or "et" or "et.exe")
        {
            string? etPath = FindWpsExecutable("et.exe");
            if (!string.IsNullOrEmpty(etPath))
            {
                return new ResolvedLaunchTarget(etPath, effectiveArgs, ["et.exe", "wps.exe", "wpsoffice.exe"]);
            }

            string? kso = FindWpsLauncher();
            if (!string.IsNullOrEmpty(kso))
            {
                return new ResolvedLaunchTarget(kso, effectiveArgs ?? "/prometheus /et", ["et.exe", "wps.exe", "wpsoffice.exe"]);
            }
        }

        if (lower is "wps" or "wps office" or "wps word" or "wps文字" or "wps 文字" or "wps.exe")
        {
            string? wpsPath = FindWpsExecutable("wps.exe");
            if (!string.IsNullOrEmpty(wpsPath))
            {
                return new ResolvedLaunchTarget(wpsPath, effectiveArgs, ["wps.exe", "et.exe", "wpp.exe", "wpsoffice.exe"]);
            }

            string? kso = FindWpsLauncher();
            if (!string.IsNullOrEmpty(kso))
            {
                return new ResolvedLaunchTarget(kso, effectiveArgs ?? "/prometheus", ["wps.exe", "et.exe", "wpp.exe", "wpsoffice.exe"]);
            }
        }

        if (lower is "wps ppt" or "wps演示" or "wps 演示" or "wpp" or "wpp.exe")
        {
            string? wppPath = FindWpsExecutable("wpp.exe");
            if (!string.IsNullOrEmpty(wppPath))
            {
                return new ResolvedLaunchTarget(wppPath, effectiveArgs, ["wpp.exe", "wps.exe", "wpsoffice.exe"]);
            }
        }

        if (lower is "excel" or "excel.exe")
        {
            string? msExcel = FindInAppPaths("excel.exe");
            if (!string.IsNullOrEmpty(msExcel))
            {
                return new ResolvedLaunchTarget(msExcel, effectiveArgs, ["excel.exe"]);
            }

            string? etFallback = FindWpsExecutable("et.exe");
            if (!string.IsNullOrEmpty(etFallback))
            {
                return new ResolvedLaunchTarget(etFallback, effectiveArgs, ["et.exe", "wps.exe", "wpsoffice.exe"]);
            }
        }

        if (lower is "qq" or "qq.exe" or "qqnt")
        {
            string? qqPath = FindFirstExisting(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tencent", "QQNT", "QQ.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tencent", "QQNT", "QQ.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tencent", "QQ", "Bin", "QQScLauncher.exe"),
                FindInAppPaths("QQ.exe"));
            if (!string.IsNullOrEmpty(qqPath))
            {
                return new ResolvedLaunchTarget(qqPath, effectiveArgs, ["QQ.exe"]);
            }
        }

        if (lower is "wechat" or "weixin" or "微信" or "wechat.exe" or "weixin.exe")
        {
            string? wxPath = FindFirstExisting(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tencent", "Weixin", "Weixin.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tencent", "WeChat", "WeChat.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tencent", "WeChat", "WeChat.exe"),
                FindInAppPaths("Weixin.exe"),
                FindInAppPaths("WeChat.exe"));
            if (!string.IsNullOrEmpty(wxPath))
            {
                return new ResolvedLaunchTarget(wxPath, effectiveArgs, ["Weixin.exe", "WeChat.exe"]);
            }
        }

        string candidateExe = lower switch
        {
            "记事本" => "notepad.exe",
            "计算器" => "calc.exe",
            "画图" => "mspaint.exe",
            _ => rawTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? rawTarget : $"{rawTarget}.exe"
        };

        // 3. Windows Registry App Paths 查找
        string? appPath = FindInAppPaths(candidateExe);
        if (!string.IsNullOrEmpty(appPath))
        {
            var expected = new List<string> { Path.GetFileName(appPath) };
            AddRelatedAppExeNames(Path.GetFileName(appPath), expected);
            return new ResolvedLaunchTarget(appPath, effectiveArgs, expected);
        }

        // 4. 系统 PATH 环境变量查找
        string? fromPath = FindInEnvironmentPath(candidateExe);
        if (!string.IsNullOrEmpty(fromPath))
        {
            var expected = new List<string> { Path.GetFileName(fromPath) };
            AddRelatedAppExeNames(Path.GetFileName(fromPath), expected);
            return new ResolvedLaunchTarget(fromPath, effectiveArgs, expected);
        }

        // 5. 兜底通过 ShellExecute 拉起（支持 UWP 协议、App Execution Aliases 或系统内置命令）
        var fallbackExpected = new List<string> { candidateExe };
        AddRelatedAppExeNames(candidateExe, fallbackExpected);
        return new ResolvedLaunchTarget(rawTarget, effectiveArgs, fallbackExpected);
    }

    internal static void AddRelatedAppExeNames(string exeName, List<string> targetList)
    {
        if (exeName.Equals("FeverGamesLauncher.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("FeverGamesInstaller.exe", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string name in new[] { "FeverGamesLauncher.exe", "FeverGamesInstaller.exe" })
            {
                if (!targetList.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    targetList.Add(name);
                }
            }

            return;
        }

        if (exeName.Equals("steam.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string name in new[] { "steam.exe", "steamwebhelper.exe" })
            {
                if (!targetList.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    targetList.Add(name);
                }
            }

            return;
        }

        if (exeName.Equals("et.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("wps.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("wpp.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("ksolaunch.exe", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string name in new[] { "et.exe", "wps.exe", "wpp.exe", "wpsoffice.exe" })
            {
                if (!targetList.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    targetList.Add(name);
                }
            }
        }
        else if (exeName.Equals("calc.exe", StringComparison.OrdinalIgnoreCase))
        {
            targetList.Add("CalculatorApp.exe");
            targetList.Add("ApplicationFrameHost.exe");
        }
    }

    internal static string? FindWpsExecutable(string exeName)
    {
        string?[] registryRoots =
        [
            ReadRegistryString(Microsoft.Win32.Registry.CurrentUser, @"Software\Kingsoft\Office\6.0\Common", "InstallRoot"),
            ReadRegistryString(Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Kingsoft\Office\6.0\Common", "InstallRoot"),
            ReadRegistryString(Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Kingsoft\Office\6.0\Common", "InstallRoot")
        ];

        foreach (string? root in registryRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string candidate = Path.Combine(root.Trim(), "office6", exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        string localWps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kingsoft", "WPS Office");
        if (Directory.Exists(localWps))
        {
            try
            {
                string? newest = Directory.GetDirectories(localWps)
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .Select(d => Path.Combine(d, "office6", exeName))
                    .FirstOrDefault(File.Exists);
                if (!string.IsNullOrEmpty(newest))
                {
                    return newest;
                }
            }
            catch
            {
            }
        }

        return FindInAppPaths(exeName);
    }

    internal static string? FindFirstExisting(params string?[] candidates)
    {
        foreach (string? path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    internal static string? FindWpsLauncher()
    {
        string localKso = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kingsoft", "WPS Office", "ksolaunch.exe");
        return File.Exists(localKso) ? localKso : null;
    }

    internal static string? FindInAppPaths(string exeName)
    {
        string subKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
        string? path = ReadRegistryString(Microsoft.Win32.Registry.CurrentUser, subKey, string.Empty)
                       ?? ReadRegistryString(Microsoft.Win32.Registry.LocalMachine, subKey, string.Empty);
        if (!string.IsNullOrWhiteSpace(path))
        {
            string unquoted = path.Trim().Trim('"');
            if (File.Exists(unquoted))
            {
                return unquoted;
            }
        }

        return null;
    }

    internal static string? FindInEnvironmentPath(string exeName)
    {
        string? envPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(envPath))
        {
            return null;
        }

        foreach (string rawDir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(rawDir.Trim().Trim('"'), exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    internal static string? ReadRegistryString(RegistryKey root, string subKey, string valueName)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    internal static readonly HashSet<string> DangerousScriptHostExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe",
        "powershell.exe",
        "pwsh.exe",
        "wscript.exe",
        "cscript.exe",
        "mshta.exe",
        "rundll32.exe",
        "regsvr32.exe",
        "msiexec.exe",
        "certutil.exe",
        "bitsadmin.exe",
        "schtasks.exe",
        "forfiles.exe"
    };

    internal static readonly HashSet<string> DangerousScriptFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat",
        ".cmd",
        ".ps1",
        ".psm1",
        ".psd1",
        ".vbs",
        ".vbe",
        ".js",
        ".jse",
        ".wsf",
        ".wsh",
        ".hta",
        ".scr",
        ".pif",
        ".com",
        ".reg",
        ".msc",
        ".inf",
        ".cpl",
        ".msi",
        ".msp",
        ".appref-ms",
        ".application",
        ".settingcontent-ms",
        ".library-ms",
        ".jar",
        ".py",
        ".pyw"
    };

    internal static bool IsDeniedOrDangerousLaunchTarget(
        string targetPath,
        string exeOrFileName,
        string? arguments,
        out string reason)
    {
        if (HardDenyList.IsUnconditionallyDeniedExe(exeOrFileName))
        {
            reason = $"目标 '{exeOrFileName}' 位于安全硬黑名单，禁止启动。";
            return true;
        }

        string ext = Path.GetExtension(targetPath);
        if (!string.IsNullOrEmpty(ext) && DangerousScriptFileExtensions.Contains(ext))
        {
            reason = $"A-9 安全边界：脚本或高危文件类型 '{ext}'（'{exeOrFileName}'）禁止通过 launch_app 直接执行。";
            return true;
        }

        string normalizedExe = exeOrFileName.Contains('.', StringComparison.Ordinal)
            ? exeOrFileName
            : exeOrFileName + ".exe";
        if (DangerousScriptHostExeNames.Contains(normalizedExe))
        {
            reason = $"A-9 安全边界：命令解释器或脚本宿主 '{normalizedExe}' 禁止通过 launch_app 执行（无论是否 permissive 模式）。";
            return true;
        }

        _ = arguments;
        reason = string.Empty;
        return false;
    }

    internal static string? TryResolveLnkTargetPath(string lnkPath)
    {
        object? shellLinkObj = null;
        try
        {
            shellLinkObj = new ShellLinkCoClass();
            var persistFile = (IPersistFile)shellLinkObj;
            persistFile.Load(lnkPath, 0);

            var shellLink = (IShellLinkW)shellLinkObj;
            var sb = new StringBuilder(1024);
            shellLink.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            string resolved = sb.ToString().Trim();
            return string.IsNullOrWhiteSpace(resolved) ? null : Environment.ExpandEnvironmentVariables(resolved);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shellLinkObj is not null && Marshal.IsComObject(shellLinkObj))
            {
                _ = Marshal.FinalReleaseComObject(shellLinkObj);
            }
        }
    }

    internal static string? TryResolveUrlProtocolTargetPath(string urlFilePath)
    {
        try
        {
            string? urlValue = null;
            foreach (string rawLine in File.ReadLines(urlFilePath))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                {
                    urlValue = line[4..].Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(urlValue))
            {
                return null;
            }

            int colon = urlValue.IndexOf(':');
            if (colon <= 0)
            {
                return null;
            }

            string scheme = urlValue[..colon].Trim();
            if (string.Equals(scheme, "file", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(urlValue, UriKind.Absolute, out Uri? fileUri) && fileUri.IsFile)
                {
                    return fileUri.LocalPath;
                }

                return null;
            }

            string? command =
                ReadRegistryString(Microsoft.Win32.Registry.CurrentUser, $@"Software\Classes\{scheme}\shell\open\command", string.Empty)
                ?? ReadRegistryString(Microsoft.Win32.Registry.ClassesRoot, $@"{scheme}\shell\open\command", string.Empty);
            return ExtractExecutableFromCommandLine(command);
        }
        catch
        {
            return null;
        }
    }

    internal static string? ExtractExecutableFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        string trimmed = Environment.ExpandEnvironmentVariables(commandLine.Trim());
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
            {
                return trimmed[1..endQuote].Trim();
            }
        }

        int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            return trimmed[..(exeIdx + 4)].Trim().Trim('"');
        }

        int space = trimmed.IndexOf(' ');
        return (space > 0 ? trimmed[..space] : trimmed).Trim().Trim('"');
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private sealed class ShellLinkCoClass
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
