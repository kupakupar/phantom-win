using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;

namespace PhantomWin.Host.Tools;

/// <summary>
/// MCP 工具参数归一化、执行通道路由判定、请求摘要哈希及控件签名生成器。
/// </summary>
internal static class ActInputNormalizerAndRouter
{
    internal static bool IsExtendedMouseAction(ActionKind action) =>
        action is ActionKind.Click
            or ActionKind.DoubleClick
            or ActionKind.RightClick
            or ActionKind.MiddleClick
            or ActionKind.Hover
            or ActionKind.ScrollWheel
            or ActionKind.Drag;

    internal static string ResolveActTier(
        string? normalizedAdapter,
        string normalizedDeliveryMode,
        ActionKind parsedAction,
        bool isManagedBrowser,
        bool hasElementRef,
        bool canBackgroundMouse,
        bool allowFocusFallback)
    {
        if (normalizedAdapter is not null)
        {
            return normalizedAdapter switch
            {
                "cdp" => ExecutionTiers.Tier3ChromiumCdp,
                "win32msg" => ExecutionTiers.Tier2Win32Msg,
                "direct" => ExecutionTiers.Tier4DirectFallback,
                _ => ExecutionTiers.Tier1Uia
            };
        }

        if (isManagedBrowser)
        {
            return ExecutionTiers.Tier3ChromiumCdp;
        }

        if (string.Equals(normalizedDeliveryMode, "foreground", StringComparison.Ordinal))
        {
            return ExecutionTiers.Tier4DirectFallback;
        }

        if (string.Equals(normalizedDeliveryMode, "background", StringComparison.Ordinal))
        {
            if (parsedAction == ActionKind.PressKey)
            {
                return ExecutionTiers.Tier4DirectFallback;
            }

            return IsExtendedMouseAction(parsedAction) ? ExecutionTiers.Tier2Win32Msg : ExecutionTiers.Tier1Uia;
        }

        if (parsedAction == ActionKind.PressKey)
        {
            return ExecutionTiers.Tier4DirectFallback;
        }

        if (IsExtendedMouseAction(parsedAction))
        {
            if (canBackgroundMouse || parsedAction == ActionKind.Click)
            {
                return ExecutionTiers.Tier2Win32Msg;
            }

            return ExecutionTiers.Tier4DirectFallback;
        }

        if (parsedAction == ActionKind.SetText && !hasElementRef && allowFocusFallback)
        {
            return ExecutionTiers.Tier4DirectFallback;
        }

        return ExecutionTiers.Tier1Uia;
    }

    internal static bool TryNormalizeAdapter(string? rawAdapter, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(rawAdapter))
        {
            normalized = null;
            return true;
        }

        string candidate = rawAdapter.Trim().ToLowerInvariant();
        if (candidate is "uia" or "win32msg" or "cdp" or "direct")
        {
            normalized = candidate;
            return true;
        }

        normalized = null;
        return false;
    }

    internal static bool TryNormalizeDeliveryMode(string? rawMode, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
        {
            normalized = "auto";
            return true;
        }

        string candidate = rawMode.Trim().ToLowerInvariant();
        if (candidate is "auto" or "background" or "foreground")
        {
            normalized = candidate;
            return true;
        }

        normalized = "auto";
        return false;
    }

    internal static bool TryNormalizeCoordSpace(string? rawSpace, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(rawSpace))
        {
            normalized = "frame";
            return true;
        }

        string candidate = rawSpace.Trim().ToLowerInvariant();
        if (candidate is "frame" or "image")
        {
            normalized = candidate;
            return true;
        }

        normalized = "frame";
        return false;
    }

    internal static bool TryNormalizeAfterImageMode(string? rawMode, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
        {
            normalized = "none";
            return true;
        }

        string candidate = rawMode.Trim().ToLowerInvariant();
        if (candidate is "none" or "roi" or "window")
        {
            normalized = candidate;
            return true;
        }

        normalized = "none";
        return false;
    }

    internal static bool IsValidWin32TextMode(string rawMode)
    {
        string normalized = rawMode.Trim().ToLowerInvariant();
        return normalized is "em_replacesel" or "wm_char" or "replace_all" or "paste" or "replace_all_paste";
    }

    internal static byte[]? TryDecodeBase64Bytes(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(base64);
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryResolveManagedBrowserExecutable(
        string? requestedPath,
        out string resolvedPath,
        out ErrorCode error,
        out string detail)
    {
        resolvedPath = string.Empty;
        error = ErrorCode.None;
        detail = string.Empty;

        if (!string.IsNullOrWhiteSpace(requestedPath))
        {
            string trimmed = requestedPath.Trim();
            string fileName = Path.GetFileName(trimmed);
            if (!BrowserCatalog.IsManagedChromiumBrowserExe(fileName))
            {
                error = ErrorCode.ERR_NOT_AUTHORIZED;
                detail = $"可执行文件 '{fileName}' 不在托管浏览器白名单进程列表中。";
                return false;
            }

            string full = Path.GetFullPath(trimmed);
            if (!File.Exists(full))
            {
                error = ErrorCode.ERR_INVALID_ARGUMENT;
                detail = $"找不到指定的浏览器可执行文件：{full}";
                return false;
            }

            if (!ExecutableTrustValidator.TryResolvePhysicalPath(full, out string physicalPath, out string resolveFailReason))
            {
                error = ErrorCode.ERR_NOT_AUTHORIZED;
                detail = resolveFailReason;
                return false;
            }

            string physicalFileName = Path.GetFileName(physicalPath);
            if (!BrowserCatalog.IsManagedChromiumBrowserExe(physicalFileName))
            {
                error = ErrorCode.ERR_NOT_AUTHORIZED;
                detail = $"物理可执行文件 '{physicalFileName}' 不在托管浏览器白名单进程列表中（拒绝重解析伪装路径）。";
                return false;
            }

            resolvedPath = physicalPath;
            return true;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] candidates =
        [
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(pf86, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(localAppData, "Programs", "Opera", "opera.exe"),
            Path.Combine(pf, "Opera", "opera.exe"),
            Path.Combine(localAppData, "Vivaldi", "Application", "vivaldi.exe"),
            Path.Combine(pf, "Vivaldi", "Application", "vivaldi.exe"),
            Path.Combine(localAppData, "Chromium", "Application", "chromium.exe")
        ];

        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                File.Exists(candidate) &&
                ExecutableTrustValidator.TryResolvePhysicalPath(candidate, out string physicalCandidate, out _) &&
                BrowserCatalog.IsManagedChromiumBrowserExe(physicalCandidate))
            {
                resolvedPath = physicalCandidate;
                return true;
            }
        }

        error = ErrorCode.ERR_UNSUPPORTED_BACKGROUND;
        detail = "未在本机发现可用的受支持 Chromium 浏览器可执行文件（msedge/chrome/chromium/brave/opera/vivaldi）。";
        return false;
    }

    internal static bool TryParseObserveRegion(string? region, out ScreenRect? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (string.IsNullOrWhiteSpace(region))
        {
            return true;
        }

        string trimmed = region.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "region JSON 必须为对象。";
                    return false;
                }

                JsonElement obj = doc.RootElement;
                if (TryGetJsonInt(obj, "left", out int left) &&
                    TryGetJsonInt(obj, "top", out int top) &&
                    TryGetJsonInt(obj, "right", out int right) &&
                    TryGetJsonInt(obj, "bottom", out int bottom))
                {
                    if (right <= left || bottom <= top)
                    {
                        error = $"region 矩形必须满足 right > left 且 bottom > top：({left},{top},{right},{bottom})。";
                        return false;
                    }

                    parsed = new ScreenRect(left, top, right, bottom);
                    return true;
                }

                if (TryGetJsonInt(obj, "x", out int x) &&
                    TryGetJsonInt(obj, "y", out int y) &&
                    TryGetJsonInt(obj, "width", out int width) &&
                    TryGetJsonInt(obj, "height", out int height))
                {
                    if (width <= 0 || height <= 0)
                    {
                        error = $"region 宽高必须为正数：({x},{y},{width},{height})。";
                        return false;
                    }

                    try
                    {
                        int rightBound = checked(x + width);
                        int bottomBound = checked(y + height);
                        parsed = new ScreenRect(x, y, rightBound, bottomBound);
                        return true;
                    }
                    catch (OverflowException)
                    {
                        error = $"region 矩形坐标相加发生整数溢出：({x},{y},{width},{height})。";
                        return false;
                    }
                }

                error = "region JSON 对象必须包含 left/top/right/bottom 或 x/y/width/height。";
                return false;
            }
            catch (JsonException ex)
            {
                error = $"region JSON 解析失败：{ex.Message}";
                return false;
            }
        }

        string[] parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int b))
        {
            error = $"region 格式无效 '{region}'，预期为 \"left,top,right,bottom\"（例如 \"100,100,400,300\"）或 JSON 矩形对象。";
            return false;
        }

        if (r <= l || b <= t)
        {
            error = $"region 矩形必须满足 right > left 且 bottom > top：({l},{t},{r},{b})。";
            return false;
        }

        parsed = new ScreenRect(l, t, r, b);
        return true;
    }

    internal static bool TryGetJsonInt(JsonElement obj, string propName, out int value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Number &&
                prop.Value.TryGetInt32(out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    internal static string NormalizeControlType(string rawControlType)
    {
        if (string.IsNullOrWhiteSpace(rawControlType))
        {
            return "Unknown";
        }

        string trimmed = rawControlType.Trim();
        const string prefix = "ControlType.";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..]
            : trimmed;
    }

    internal static ElementSnapshotSummary FilterSnapshotSummaryByQuery(ElementSnapshotSummary summary, string trimmedQuery)
    {
        var matched = new List<ObservedElement>();
        foreach (ObservedElement elem in summary.Elements)
        {
            string ctrl = NormalizeControlType(elem.Fingerprint.ControlType);
            if ((!string.IsNullOrEmpty(elem.Fingerprint.Name) && elem.Fingerprint.Name.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(elem.Fingerprint.AutomationId) && elem.Fingerprint.AutomationId.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(elem.SafeValuePreview) && elem.SafeValuePreview.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)) ||
                ctrl.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(elem);
            }
        }

        return summary with { Elements = matched };
    }

    internal static bool TryParseEnumStrict<TEnum>(string? raw, out TEnum value) where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (int.TryParse(trimmed, out _) || long.TryParse(trimmed, out _))
        {
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out value) && Enum.IsDefined(value);
    }

    internal static string ComputeActParametersHash(
        ActionKind action,
        string? value,
        bool? toggleState,
        double? scrollH,
        double? scrollV,
        string? expect,
        string? adapter = null,
        string? frameId = null,
        double? frameX = null,
        double? frameY = null,
        string? textMode = null,
        string? cssSelector = null,
        string? targetUrl = null)
    {
        string valuePart = value is null ? "<null>" : $"len={value.Length}:sha={ComputeSha256Hex(value)}";
        string togglePart = toggleState?.ToString() ?? "<null>";
        string scrollHPart = scrollH?.ToString("R", CultureInfo.InvariantCulture) ?? "<null>";
        string scrollVPart = scrollV?.ToString("R", CultureInfo.InvariantCulture) ?? "<null>";
        string expectPart = expect is null ? "<null>" : $"len={expect.Length}:sha={ComputeSha256Hex(expect)}";
        string adapterPart = adapter ?? "<null>";
        string frameIdPart = frameId ?? "<null>";
        string frameXPart = frameX?.ToString("R", CultureInfo.InvariantCulture) ?? "<null>";
        string frameYPart = frameY?.ToString("R", CultureInfo.InvariantCulture) ?? "<null>";
        string textModePart = textMode ?? "<null>";
        string selectorPart = cssSelector is null ? "<null>" : $"len={cssSelector.Length}:sha={ComputeSha256Hex(cssSelector)}";
        string urlPart = targetUrl is null ? "<null>" : $"len={targetUrl.Length}:sha={ComputeSha256Hex(targetUrl)}";
        return ComputeSha256Hex(
            $"{action}|{valuePart}|{togglePart}|{scrollHPart}|{scrollVPart}|{expectPart}|{adapterPart}|{frameIdPart}|{frameXPart}|{frameYPart}|{textModePart}|{selectorPart}|{urlPart}");
    }

    internal static string ComputeActRequestDigest(
        WindowRef wref,
        ElementRef elementRef,
        string? adapter,
        string? frameId,
        string actionParametersHash) =>
        ComputeSha256Hex($"{wref.Value}|{elementRef}|{adapter ?? "<null>"}|{frameId ?? "<null>"}|{actionParametersHash}");

    internal static string ComputeElementFingerprintHash(ElementFingerprint fp)
    {
        string rid = string.Join('.', fp.RuntimeId);
        return ComputeSha256Hex($"{fp.WindowGeneration}|{rid}|{fp.ControlType}|{fp.AutomationId}|{fp.Name}|{fp.AncestorPathHash}");
    }

    internal static string ComputeSha256Hex(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    internal static string BuildControlSignature(
        ObservedElement? observedElement,
        WindowIdentityResolver.Win32ChildControlInfo? win32Child,
        WindowFramework framework,
        string controlType)
    {
        if (observedElement is not null)
        {
            ElementFingerprint fp = observedElement.Fingerprint;
            if (!string.IsNullOrWhiteSpace(fp.AutomationId))
            {
                return $"aid:{TruncateSignatureSegment(fp.AutomationId, 64)}";
            }

            if (!string.IsNullOrWhiteSpace(fp.Name))
            {
                return $"name:{TruncateSignatureSegment(fp.Name, 64)}";
            }

            if (!string.IsNullOrWhiteSpace(fp.AncestorPathHash))
            {
                return $"path:{TruncateSignatureSegment(fp.AncestorPathHash, 64)}";
            }
        }

        if (win32Child is not null)
        {
            string label = string.IsNullOrWhiteSpace(win32Child.Text)
                ? string.Empty
                : TruncateSignatureSegment(win32Child.Text, 48);
            return $"win32:{win32Child.ClassName}:{label}";
        }

        return $"coord:{framework}:{controlType}";
    }

    internal static string TruncateSignatureSegment(string raw, int maxChars)
    {
        string trimmed = raw.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars];
    }
}
