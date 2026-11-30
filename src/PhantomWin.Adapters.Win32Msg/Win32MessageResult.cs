using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>受控允许的原生 Win32 控件类型。</summary>
public enum Win32ControlKind
{
    Edit = 1,
    Button = 2
}

/// <summary>文本消息投递模式。</summary>
public enum TextDeliveryMode
{
    EmReplaceSel = 0,
    WmChar = 1
}

/// <summary>按钮与命令投递模式。</summary>
public enum ButtonDeliveryMode
{
    BmClick = 0,
    WmCommand = 1
}

/// <summary>通过准入网关核验的目标 Win32 原生控件描述符。</summary>
public sealed record Win32ControlTarget(
    long ControlHwnd,
    long RootWindowHwnd,
    int ProcessId,
    string ControlClassName,
    Win32ControlKind ControlKind,
    WindowFramework DetectedRootFramework);

/// <summary>Win32 消息准入网关判定结果。</summary>
public sealed record Win32AllowlistDecision(
    bool Allowed,
    ErrorCode Error,
    string Detail,
    Win32ControlTarget? Target = null);

/// <summary>只读光标形状与前台安全探针报告。</summary>
public sealed record CursorSafetyReport(
    bool IsSafe,
    long BaselineForegroundHwnd,
    long PostForegroundHwnd,
    long BaselineHCursor,
    long PostHCursor,
    int BaselineCursorX,
    int BaselineCursorY,
    int PostCursorX,
    int PostCursorY,
    long TargetClassHCursor,
    bool TargetIsForegroundThread,
    bool PhysicalCursorInsideTarget,
    bool ForegroundOrTargetHasCapture,
    bool TargetInMenuMode,
    bool HCursorChanged,
    bool ForegroundChanged,
    bool CursorMoved,
    string Detail);

/// <summary>Win32 消息投递适配器统一执行结果。</summary>
public sealed record Win32MessageDispatchResult(
    bool Success,
    ErrorCode Error,
    bool Dispatched,
    bool Confirmed,
    string Detail,
    Win32ControlTarget? Target = null,
    string? ReadbackText = null,
    TargetLogical? DispatchedLogicalPoint = null,
    CursorSafetyReport? CursorProbe = null);
