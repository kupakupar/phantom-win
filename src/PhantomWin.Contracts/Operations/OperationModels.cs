using System.Text.Json.Serialization;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;

namespace PhantomWin.Contracts.Operations;

[JsonConverter(typeof(JsonStringEnumConverter<OperationStatus>))]
public enum OperationStatus
{
    Ok = 0,
    Rejected = 1,
    Failed = 2,
    UnknownOutcome = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<GuardVerdict>))]
public enum GuardVerdict
{
    Clean = 0,
    Violated = 1,
    Suspect = 2,
    Unobserved = 3
}

[JsonConverter(typeof(JsonStringEnumConverter<BorderStatus>))]
public enum BorderStatus
{
    Unknown = 0,
    None = 1,
    System = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<FrameTrust>))]
public enum FrameTrust
{
    Trusted = 0,
    UntrustedOccluded = 1,
    Frozen = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<ActionKind>))]
public enum ActionKind
{
    Invoke = 0,
    SetText = 1,
    Toggle = 2,
    Select = 3,
    Expand = 4,
    Collapse = 5,
    Scroll = 6,
    ScrollIntoView = 7,
    Click = 8,
    PressKey = 9,
    DoubleClick = 10,
    RightClick = 11,
    ScrollWheel = 12,
    Drag = 13,
    Hover = 14,
    MiddleClick = 15
}

[JsonConverter(typeof(JsonStringEnumConverter<ObservationMode>))]
public enum ObservationMode
{
    Tree = 0,
    Image = 1,
    Ocr = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<WaitConditionKind>))]
public enum WaitConditionKind
{
    ElementExists = 0,
    ElementGone = 1,
    PropertyEquals = 2,
    TextContains = 3,
    WindowClosed = 4
}

[JsonConverter(typeof(JsonStringEnumConverter<AdmissionState>))]
public enum AdmissionState
{
    Unverified = 0,
    Admitted = 1,
    Rejected = 2
}

public sealed record AdmissionKey(
    WindowFramework Framework,
    string ControlType,
    ActionKind Action,
    WindowVisualState WindowState,
    string? ExeName = null,
    string? ExeVersion = null,
    string? ControlSignature = null);

public sealed record AdmissionEntry(
    AdmissionKey Key,
    AdmissionState State,
    string Source,
    DateTimeOffset UpdatedAtUtc,
    string? Notes = null);

[JsonConverter(typeof(JsonStringEnumConverter<GuardEventKind>))]
public enum GuardEventKind
{
    Heartbeat = 0,
    ForegroundChanged = 1,
    FocusChanged = 2,
    CursorMoved = 3,
    CursorShapeChanged = 4,
    ClipboardUpdated = 5,
    HardwareInputDetected = 6,
    SentinelDeactivated = 7
}

public sealed record GuardEventRecord(
    long Sequence,
    DateTimeOffset TimestampUtc,
    long MonotonicMicroseconds,
    GuardEventKind Kind,
    int Pid,
    long Hwnd,
    string? ProcessName,
    int CursorX,
    int CursorY,
    long HCursor,
    string? Detail = null);

public sealed record OperationEnvelope(
    OperationStatus Status,
    ErrorCode Reason,
    string OperationId,
    WindowRef? WindowRef,
    long Generation,
    int WorkerEpoch);

public sealed record OperationResult(
    OperationEnvelope Envelope,
    bool Dispatched,
    bool Confirmed,
    string? Tier,
    GuardVerdict Guard,
    string? Postcondition = null,
    IReadOnlyList<ObservedElement>? Candidates = null);

[JsonConverter(typeof(JsonStringEnumConverter<LedgerState>))]
public enum LedgerState
{
    Created = 0,
    Admitted = 1,
    Dispatched = 2,
    Confirmed = 3,
    Failed = 4,
    Unknown = 5
}

/// <summary>
/// run_flow 逐步终态账本回执（仅记录脱敏后的结构化执行事实，绝不落盘密码或不可信原文）。
/// </summary>
public sealed record FlowStepReceipt(
    int StepIndex,
    string Kind,
    string? WindowRef,
    OperationStatus Status,
    ErrorCode Reason,
    bool Dispatched,
    bool Confirmed,
    bool SkippedOptional,
    string? StepOperationId = null,
    string? Tier = null);

public sealed record OperationLedgerEntry(
    string OperationId,
    LedgerState State,
    OperationEnvelope Envelope,
    bool Dispatched,
    bool Confirmed,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<GuardEventRecord> LateGuardEvents,
    bool GlobalFrozen,
    IReadOnlyList<FlowStepReceipt>? FlowSteps = null);

public sealed record ProbeEnvironmentInfo(
    string OsCaption,
    string OsBuildFull,
    string Architecture,
    string DotNetVersion,
    string GpuDriverInfo,
    IReadOnlyList<string> DisplayDpis,
    DateTimeOffset CollectedAtUtc);

public sealed record ProbeResultEntry(
    string ProbeId,
    string Name,
    string Status,
    string Summary,
    double DurationMs,
    IReadOnlyDictionary<string, string>? Details = null);

public sealed record CapabilityMatrixDocument(
    string SchemaVersion,
    ProbeEnvironmentInfo Environment,
    IReadOnlyList<AdmissionEntry> Capabilities,
    IReadOnlyList<ProbeResultEntry> Probes);

/// <summary>
/// Set-of-Mark (SoM) 视觉编号标注条目，将视觉编号直接绑定至 UIA 控件引用或帧坐标。
/// </summary>
public sealed record SomMarkEntry(
    int MarkId,
    string Source,
    ElementRef? ElementRef,
    string ControlType,
    string Label,
    FramePx FrameCenter,
    FramePx FrameTopLeft,
    FramePx FrameBottomRight,
    ScreenRect ScreenBounds,
    IReadOnlyList<ActionKind> SupportedActions);

/// <summary>
/// 动作执行前后的视觉帧变化检测报告。
/// </summary>
public sealed record VisualDeltaReport(
    bool Compared,
    bool VisualChanged,
    double ChangedPixelRatio,
    string? BeforeFrameHash = null,
    string? AfterFrameHash = null,
    string? AfterFrameId = null,
    int? AfterImageWidth = null,
    int? AfterImageHeight = null,
    double? AfterImageScale = null,
    string? Detail = null);
