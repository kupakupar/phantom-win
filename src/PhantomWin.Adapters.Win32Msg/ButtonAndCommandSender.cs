using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>
/// Win32 <c>BUTTON</c> 与命令投递器：
/// 支持向标准 <c>BUTTON</c> 发送 <c>BM_CLICK</c> 或向其父窗口安全非激活投递 <c>WM_COMMAND(BN_CLICKED, controlId, controlHwnd)</c>。
/// </summary>
public sealed class ButtonAndCommandSender
{
    private const uint WmCommand = 0x0111;
    private const uint BmClick = 0x00F5;
    private const ushort BnClicked = 0;

    /// <summary>
    /// 点击或向父窗口发送通知命令。
    /// </summary>
    public Win32MessageDispatchResult ClickOrNotify(
        WindowFramework declaredFramework,
        long buttonHwnd,
        ButtonDeliveryMode mode = ButtonDeliveryMode.WmCommand,
        long? explicitParentHwnd = null,
        int? explicitControlId = null,
        WindowIdentity? expectedWindowIdentity = null,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        Win32AllowlistDecision decision = Win32MessageAllowlist.Validate(
            declaredFramework,
            buttonHwnd,
            requiredKind: Win32ControlKind.Button,
            expectedWindowIdentity: expectedWindowIdentity,
            requireEnabled: true);

        if (!decision.Allowed || decision.Target is null)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: decision.Error,
                Dispatched: false,
                Confirmed: false,
                Detail: decision.Detail,
                Target: decision.Target);
        }

        return mode switch
        {
            ButtonDeliveryMode.BmClick => ExecuteBmClick(decision.Target, messageTimeoutMs),
            ButtonDeliveryMode.WmCommand => ExecuteWmCommand(
                decision.Target,
                explicitParentHwnd,
                explicitControlId,
                messageTimeoutMs),
            _ => new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_INVALID_ARGUMENT,
                Dispatched: false,
                Confirmed: false,
                Detail: $"不支持的按钮投递模式: {mode}",
                Target: decision.Target)
        };
    }

    private static Win32MessageDispatchResult ExecuteBmClick(Win32ControlTarget target, int messageTimeoutMs)
    {
        var buttonHandle = new HWND((nint)target.ControlHwnd);
        if (!Win32SafeMessenger.TrySendTimeout(
                buttonHandle,
                BmClick,
                default,
                default,
                messageTimeoutMs,
                out _,
                out ErrorCode err,
                out string errDetail))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: err,
                Dispatched: true,
                Confirmed: false,
                Detail: $"BM_CLICK 投递失败: {errDetail}",
                Target: target);
        }

        return new Win32MessageDispatchResult(
            Success: true,
            Error: ErrorCode.None,
            Dispatched: true,
            Confirmed: true,
            Detail: "BM_CLICK 已成功投递至 BUTTON 控件。",
            Target: target);
    }

    private static Win32MessageDispatchResult ExecuteWmCommand(
        Win32ControlTarget target,
        long? explicitParentHwnd,
        int? explicitControlId,
        int messageTimeoutMs)
    {
        var buttonHandle = new HWND((nint)target.ControlHwnd);

        long parentHwnd;
        if (explicitParentHwnd.HasValue)
        {
            parentHwnd = explicitParentHwnd.Value;
        }
        else
        {
            HWND directParent = PInvoke.GetAncestor(buttonHandle, GET_ANCESTOR_FLAGS.GA_PARENT);
            if (directParent.IsNull)
            {
                directParent = PInvoke.GetParent(buttonHandle);
            }

            parentHwnd = ((IntPtr)directParent).ToInt64();
        }

        if (parentHwnd == 0 || !PInvoke.IsWindow(new HWND((nint)parentHwnd)))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Dispatched: false,
                Confirmed: false,
                Detail: "无法定位有效父窗口发送 WM_COMMAND。",
                Target: target);
        }

        int parentPid = PhantomWin.Core.Identity.WindowIdentityResolver.GetWindowProcessId(parentHwnd);
        if (parentPid != target.ProcessId)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_STALE_WINDOW,
                Dispatched: false,
                Confirmed: false,
                Detail: $"父窗口 PID ({parentPid}) 与目标按钮 PID ({target.ProcessId}) 不一致。",
                Target: target);
        }

        int controlId = explicitControlId ?? PInvoke.GetDlgCtrlID(buttonHandle);
        if (controlId <= 0 || controlId > ushort.MaxValue)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_INVALID_ARGUMENT,
                Dispatched: false,
                Confirmed: false,
                Detail: $"无效的控件 ID ({controlId})，无法构造 WM_COMMAND BN_CLICKED。",
                Target: target);
        }

        WPARAM wParam = Win32SafeMessenger.MakeWordParam(checked((ushort)controlId), BnClicked);
        LPARAM lParam = new((nint)target.ControlHwnd);

        if (!Win32SafeMessenger.TrySendTimeout(
                new HWND((nint)parentHwnd),
                WmCommand,
                wParam,
                lParam,
                messageTimeoutMs,
                out _,
                out ErrorCode err,
                out string errDetail))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: err,
                Dispatched: true,
                Confirmed: false,
                Detail: $"WM_COMMAND(BN_CLICKED, id={controlId}) 投递失败: {errDetail}",
                Target: target);
        }

        return new Win32MessageDispatchResult(
            Success: true,
            Error: ErrorCode.None,
            Dispatched: true,
            Confirmed: true,
            Detail: $"WM_COMMAND(BN_CLICKED, id={controlId}) 已非激活投递至父窗口。",
            Target: target);
    }
}
