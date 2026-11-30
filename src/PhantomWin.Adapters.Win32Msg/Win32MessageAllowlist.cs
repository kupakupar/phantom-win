using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>
/// Win32 消息投递白名单与准入网关：
/// 仅放行已确认属于 <see cref="WindowFramework.Win32Raw"/> 且真实窗口类名为
/// 标准 Win32 <c>EDIT</c> 或 <c>BUTTON</c> 的有效控件；
/// 任何其他框架、非白名单控件类或未知宿主一律拒收并返回 <see cref="ErrorCode.ERR_UNSUPPORTED_BACKGROUND"/>（零发送）。
/// </summary>
public static unsafe class Win32MessageAllowlist
{
    public const string EditClassName = "EDIT";
    public const string ButtonClassName = "BUTTON";

    private const uint WindowStyleDisabled = 0x08000000;

    private static readonly Lazy<IntegrityLevel> CurrentIntegrityLevel =
        new(() => WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId));

    internal static IntegrityLevel SelfIntegrityLevel => CurrentIntegrityLevel.Value;

    /// <summary>检查框架是否允许进入 Win32 消息投递路径。</summary>
    public static bool IsFrameworkAllowed(WindowFramework framework) =>
        framework == WindowFramework.Win32Raw;

    /// <summary>检查控件类名是否属于受控白名单（仅标准 Win32 EDIT / BUTTON）。</summary>
    public static bool IsControlClassAllowed(string? className) =>
        TryClassifyControlClass(className, out _);

    /// <summary>解析标准 Win32 控件类名为强类型枚举。</summary>
    public static bool TryClassifyControlClass(string? className, out Win32ControlKind controlKind)
    {
        if (string.Equals(className, EditClassName, StringComparison.OrdinalIgnoreCase))
        {
            controlKind = Win32ControlKind.Edit;
            return true;
        }

        if (string.Equals(className, ButtonClassName, StringComparison.OrdinalIgnoreCase))
        {
            controlKind = Win32ControlKind.Button;
            return true;
        }

        controlKind = default;
        return false;
    }

    /// <summary>
    /// 综合核验声明框架、实时窗口句柄有效性、真实控件类名、顶层宿主框架与权限完整性级别。
    /// </summary>
    public static Win32AllowlistDecision Validate(
        WindowFramework declaredFramework,
        long controlHwnd,
        Win32ControlKind? requiredKind = null,
        WindowIdentity? expectedWindowIdentity = null,
        bool requireEnabled = true)
    {
        if (!IsFrameworkAllowed(declaredFramework))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                Detail: $"框架 {declaredFramework} 不在 Win32 消息投递白名单内（仅支持 Win32Raw）。");
        }

        if (expectedWindowIdentity is not null)
        {
            Win32AllowlistDecision? identityCheck = ValidateWindowIdentity(expectedWindowIdentity);
            if (identityCheck is not null)
            {
                return identityCheck;
            }
        }

        if (controlHwnd == 0 || !PInvoke.IsWindow(new HWND((nint)controlHwnd)))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_STALE_TARGET,
                Detail: "目标控件句柄无效或已销毁。");
        }

        var controlHandle = new HWND((nint)controlHwnd);
        string controlClass = ReadRealClassNameW(controlHandle);
        if (!TryClassifyControlClass(controlClass, out Win32ControlKind actualKind))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                Detail: $"控件类 '{controlClass}' 不在 Win32 原生白名单 (EDIT/BUTTON) 内。");
        }

        HWND ancestorRoot = PInvoke.GetAncestor(controlHandle, GET_ANCESTOR_FLAGS.GA_ROOT);
        long rootHwnd = !ancestorRoot.IsNull ? ((IntPtr)ancestorRoot).ToInt64() : controlHwnd;
        if (rootHwnd == 0 || !PInvoke.IsWindow(new HWND((nint)rootHwnd)))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Detail: "所属顶层窗口句柄无效或已销毁。");
        }

        int controlPid = WindowIdentityResolver.GetWindowProcessId(controlHwnd);
        int rootPid = WindowIdentityResolver.GetWindowProcessId(rootHwnd);
        if (controlPid <= 0 || rootPid <= 0)
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Detail: "无法解析目标控件或顶层窗口进程标识。");
        }

        if (expectedWindowIdentity is not null &&
            (expectedWindowIdentity.Pid != rootPid || expectedWindowIdentity.Pid != controlPid))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Detail: $"目标窗口 PID 不一致：期望={expectedWindowIdentity.Pid}，实测根窗口={rootPid}，控件={controlPid}。");
        }

        if (expectedWindowIdentity is not null &&
            expectedWindowIdentity.Hwnd != rootHwnd &&
            expectedWindowIdentity.Hwnd != controlHwnd)
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Detail: "控件所属顶层窗口身份已发生变化。");
        }

        string rootClass = ReadRealClassNameW(new HWND((nint)rootHwnd));
        WindowFramework detectedFramework = WindowIdentityResolver.DetectFramework(rootHwnd, rootPid, rootClass);
        if (detectedFramework != WindowFramework.Win32Raw)
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                Detail: $"顶层窗口实时框架识别为 {detectedFramework} (类='{rootClass}')，非 Win32Raw，拒绝消息投递。");
        }

        IntegrityLevel targetIntegrity = WindowIdentityResolver.GetIntegrityLevel(rootPid);
        IntegrityLevel selfIntegrity = CurrentIntegrityLevel.Value;
        if (SecurityPrimitives.IsIntegrityElevatedOrUnknown(targetIntegrity, selfIntegrity))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_UIPI_ELEVATED,
                Detail: $"目标进程完整性级别 ({targetIntegrity}) 高于当前进程 ({selfIntegrity}) 或无法核验，按 UIPI fail-closed 拒收。");
        }

        if (requiredKind.HasValue && actualKind != requiredKind.Value)
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_PATTERN_UNAVAILABLE,
                Detail: $"目标控件类 '{controlClass}' ({actualKind}) 不匹配动作所需控件类型 {requiredKind.Value}。");
        }

        if (requireEnabled && !IsControlAndAncestorsEnabled(controlHandle, new HWND((nint)rootHwnd)))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_ELEMENT_DISABLED,
                Detail: "目标控件或其父容器/宿主窗口当前处于禁用状态。");
        }

        var target = new Win32ControlTarget(
            ControlHwnd: controlHwnd,
            RootWindowHwnd: rootHwnd,
            ProcessId: rootPid,
            ControlClassName: controlClass,
            ControlKind: actualKind,
            DetectedRootFramework: detectedFramework);

        return new Win32AllowlistDecision(
            Allowed: true,
            Error: ErrorCode.None,
            Detail: $"准入通过: {controlClass} ({detectedFramework})。",
            Target: target);
    }

    internal static string ReadRealClassNameW(HWND handle)
    {
        if (handle.IsNull || !PInvoke.IsWindow(handle))
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[256];
        int length = PInvoke.GetClassName(handle, buffer);
        return length > 0 ? new string(buffer[..length]) : string.Empty;
    }

    private static bool IsControlAndAncestorsEnabled(HWND controlHandle, HWND rootHandle)
    {
        const uint windowStyleChild = 0x40000000;
        HWND current = controlHandle;
        bool checkedRoot = false;
        bool reachedBoundary = false;

        for (int depth = 0; depth < 64 && !current.IsNull; depth++)
        {
            if (!IsControlEnabled(current))
            {
                return false;
            }

            if (current == rootHandle)
            {
                checkedRoot = true;
                reachedBoundary = true;
                break;
            }

            uint style = unchecked((uint)PInvoke.GetWindowLongPtr(current, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            if ((style & windowStyleChild) == 0)
            {
                reachedBoundary = true;
                break;
            }

            HWND parent = PInvoke.GetAncestor(current, GET_ANCESTOR_FLAGS.GA_PARENT);
            if (parent.IsNull || parent == current)
            {
                return false;
            }

            current = parent;
        }

        if (!reachedBoundary)
        {
            return false;
        }

        if (!checkedRoot && !rootHandle.IsNull && PInvoke.IsWindow(rootHandle) && !IsControlEnabled(rootHandle))
        {
            return false;
        }

        return true;
    }

    private static bool IsControlEnabled(HWND handle)
    {
        if (!PInvoke.IsWindowEnabled(handle))
        {
            return false;
        }

        uint style = unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
        return (style & WindowStyleDisabled) == 0;
    }

    private static Win32AllowlistDecision? ValidateWindowIdentity(WindowIdentity expected)
    {
        if (expected.Hwnd == 0 || !PInvoke.IsWindow(new HWND((nint)expected.Hwnd)))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Detail: "目标窗口句柄已失效。");
        }

        int livePid = WindowIdentityResolver.GetWindowProcessId(expected.Hwnd);
        if (livePid <= 0 || livePid != expected.Pid)
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Detail: $"窗口 PID 变更或无效：期望={expected.Pid}，实测={livePid}。");
        }

        if (expected.ProcessStartTimeUtcTicks > 0)
        {
            long liveStartTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(livePid);
            if (liveStartTicks != expected.ProcessStartTimeUtcTicks)
            {
                return new Win32AllowlistDecision(
                    Allowed: false,
                    Error: ErrorCode.ERR_STALE_WINDOW,
                    Detail: "目标进程已重建（启动时间不匹配）。");
            }
        }

        return null;
    }
}
