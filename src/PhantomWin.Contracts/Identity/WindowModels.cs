namespace PhantomWin.Contracts.Identity;

public readonly record struct WindowRef(string Value)
{
    public override string ToString() => Value;
}

public enum WindowFramework
{
    Unknown = 0,
    Win32Raw = 1,
    WinForms = 2,
    Wpf = 3,
    Uwp = 4,
    WinUi3 = 5,
    Chromium = 6,
    Electron = 7,
    WebView2 = 8,
    Canvas = 9,
    Cef = 10
}

public enum WindowVisualState
{
    Visible = 0,
    Occluded = 1,
    Minimized = 2,
    Cloaked = 3
}

public enum IntegrityLevel
{
    Unknown = 0,
    Untrusted = 1,
    Low = 2,
    Medium = 3,
    MediumPlus = 4,
    High = 5,
    System = 6,
    Protected = 7
}

public enum DpiAwarenessKind
{
    Unaware = 0,
    SystemAware = 1,
    PerMonitorV1 = 2,
    PerMonitorV2 = 3
}

public enum AuthorizationScope
{
    Denied = 0,
    ReadOnly = 1,
    ReadWrite = 2
}

public sealed record WindowIdentity(
    int SessionId,
    string DesktopName,
    int Pid,
    long ProcessStartTimeUtcTicks,
    long Hwnd,
    long Generation,
    int HostEpoch,
    int ContentPid = 0,
    long ContentHwnd = 0);

public sealed record WindowSummary(
    WindowRef WindowRef,
    string ExeName,
    string? Title,
    WindowVisualState State,
    bool Authorized,
    bool IsManagedBrowser = false,
    WindowFramework? Framework = null,
    AuthorizationScope? AuthorizedScope = null,
    bool? AllowCapture = null,
    bool? AllowBackgroundClick = null,
    bool? AllowUnverified = null,
    int? LearnedUnsafeCount = null);

public sealed record WindowProfile(
    WindowRef WindowRef,
    WindowIdentity Identity,
    string ExeName,
    string ExePath,
    string? ExeVersion,
    string Title,
    string ClassName,
    WindowFramework Framework,
    IntegrityLevel Integrity,
    int MonitorDpi,
    DpiAwarenessKind Awareness,
    WindowVisualState State,
    bool CaptureProtected,
    AuthorizationScope AuthorizedScope,
    bool AllowCapture,
    bool AllowUnverified,
    IReadOnlyList<Operations.AdmissionKey> AdmittedActions,
    IReadOnlyList<Operations.AdmissionKey> LearnedUnsafe,
    bool IsManagedBrowser = false,
    bool AllowBackgroundClick = false);
