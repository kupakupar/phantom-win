using System.Text.Json.Serialization;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Contracts.Ipc;

[JsonConverter(typeof(JsonStringEnumConverter<IpcMethod>))]
public enum IpcMethod
{
    Ping = 0,
    Shutdown = 1,
    ObserveTree = 2,
    ExecuteAction = 3,
    WaitFor = 4,
    CaptureFrame = 5,
    RunOcr = 6,
    InvalidateWindow = 7,
    LaunchManaged = 8,
    CloseManaged = 9,
    ExecuteBrowserAction = 10,
    ExecuteActionBatch = 11,
    ObserveSom = 12
}

public sealed record IpcRequest(
    string RequestId,
    string OperationId,
    IpcMethod Method,
    int TimeoutMs,
    string PayloadJson);

public sealed record IpcResponse(
    string RequestId,
    bool Success,
    ErrorCode Error,
    string? ErrorMessage,
    bool Dispatched,
    string? PayloadJson,
    long LatestGeometryVersion = 0);

public sealed record ObserveTreePayload(
    WindowIdentity Target,
    string? Query,
    ElementRef? ElementRef,
    string? SinceSnapshotId,
    int MaxNodes = 150,
    int MaxDepth = 12,
    bool InteractiveOnly = false);

public sealed record ExecuteActionPayload(
    WindowIdentity Target,
    ElementRef ElementRef,
    ActionKind Action,
    string? TextValue = null,
    bool? DesiredToggleState = null,
    double? ScrollHorizontalPercent = null,
    double? ScrollVerticalPercent = null,
    string? ExpectCondition = null,
    string? FrameId = null,
    long? GeometryVersion = null,
    FrameGeometry? FrameGeometry = null,
    FramePx? FramePoint = null,
    ScreenPx? ScreenPoint = null,
    string? AdapterHint = null,
    WindowFramework DeclaredFramework = WindowFramework.Unknown,
    string? TextMode = null,
    long ExpectedControlHwnd = 0,
    string? ExpectedControlClass = null,
    string? ExpectedControlLabel = null,
    bool AllowBackgroundClick = false,
    bool AllowFocusFallback = false,
    bool RestoreFocus = true,
    ScreenRect? ElementScreenBounds = null,
    string? DeliveryMode = null,
    FramePx? EndFramePoint = null,
    ScreenPx? EndScreenPoint = null,
    int WheelDeltaY = 0,
    int WheelDeltaX = 0,
    int DragSteps = 10,
    int DragDurationMs = 120,
    int HoldMs = 0);

public sealed record BatchActionStep(
    string StepOperationId,
    ExecuteActionPayload? Action = null,
    int DelayMs = 0);

public sealed record ExecuteActionBatchPayload(
    WindowIdentity Target,
    IReadOnlyList<BatchActionStep> Steps,
    bool AllowFocusFallback = false,
    bool RestoreFocus = true,
    string? DeliveryMode = null);

public sealed record ExecuteActionBatchResult(
    bool AllSucceeded,
    int CompletedCount,
    int FocusSwitchCount,
    IReadOnlyList<OperationResult> Results,
    string? Detail = null);

public sealed record WaitForPayload(
    WindowIdentity Target,
    WaitConditionKind Condition,
    string? QueryOrProperty,
    string? ExpectedValue,
    int TimeoutMs);

public sealed record WaitForResult(
    bool Matched,
    double ElapsedMs,
    string? SnapshotId,
    string? Detail);

public sealed record PingResult(
    int WorkerPid,
    int WorkerEpoch,
    DateTimeOffset StartedAtUtc,
    string? BuildVersion = null,
    int IpcProtocolVersion = 0);

public sealed record CaptureFramePayload(
    WindowIdentity Target,
    ScreenRect? Region = null,
    WindowRef? WindowRef = null,
    WindowFramework? KnownFramework = null,
    bool IsManagedBrowser = false,
    int MaxImageEdge = 0,
    bool EncodeImage = true,
    string? CompareBaselineHash = null,
    ScreenRect? RoiCropInFrame = null);

public sealed record CaptureFrameResult(
    FrameGeometry Geometry,
    BorderStatus Border,
    FrameTrust Trust,
    string? ImageBase64Png,
    string FrameHash,
    int ImageWidth = 0,
    int ImageHeight = 0,
    double ImageScale = 1.0,
    string? ImageMimeType = null,
    VisualDeltaReport? VisualDelta = null);

public sealed record RunOcrPayload(
    WindowIdentity Target,
    ScreenRect? Region = null,
    WindowRef? WindowRef = null,
    WindowFramework? KnownFramework = null,
    bool IsManagedBrowser = false,
    string? Query = null,
    string? LanguageTag = null,
    int MaxNodes = 150,
    int MaxDepth = 12,
    bool IncludeUiaCrossConfirm = true,
    bool ForceUpscale2x = false,
    bool IncludeImage = false,
    int MaxImageEdge = 1280,
    bool InteractiveOnly = false);

public sealed record OcrLinePayload(
    string Text,
    string RawText,
    FramePx TopLeft,
    FramePx BottomRight,
    bool WasUpscaled2x);

public sealed record OcrBoundTargetPayload(
    bool IsActionable,
    ErrorCode ErrorCode,
    string RejectionReason,
    string? DiagnosticMessage,
    string Text,
    FramePx FrameTopLeft,
    FramePx FrameBottomRight,
    ScreenRect ScreenBounds,
    ScreenPx ScreenCenter,
    ClientPx ClientCenter,
    TargetLogical TargetLogicalCenter,
    ObservedElement? Target);

public sealed record RunOcrResult(
    FrameGeometry Geometry,
    BorderStatus Border,
    FrameTrust Trust,
    string FrameHash,
    string? ImageBase64Png,
    string LanguageTag,
    string NormalizedFullText,
    bool UsedTiling,
    int TileCount,
    bool UsedSmallTextUpscale,
    int UpscaledRegionCount,
    IReadOnlyList<OcrLinePayload> Lines,
    IReadOnlyList<OcrBoundTargetPayload> Targets,
    ElementSnapshotSummary? Snapshot,
    int ImageWidth = 0,
    int ImageHeight = 0,
    double ImageScale = 1.0);

public sealed record ObserveSomPayload(
    WindowIdentity Target,
    ScreenRect? Region = null,
    WindowRef? WindowRef = null,
    WindowFramework? KnownFramework = null,
    bool IsManagedBrowser = false,
    string? Query = null,
    int MaxNodes = 150,
    int MaxDepth = 12,
    int MaxMarks = 60,
    int MaxImageEdge = 1280,
    bool ForceUpscale2x = false);

public sealed record ObserveSomResult(
    FrameGeometry Geometry,
    BorderStatus Border,
    FrameTrust Trust,
    string FrameHash,
    string? ImageBase64Png,
    int ImageWidth,
    int ImageHeight,
    double ImageScale,
    IReadOnlyList<SomMarkEntry> Marks,
    ElementSnapshotSummary? Snapshot,
    bool UsedOcrFallback);

public sealed record LaunchManagedPayload(
    string? ExecutablePath = null,
    string? InitialUrl = null,
    IReadOnlyList<string>? AllowedOrigins = null,
    IReadOnlyList<string>? AllowedHostPatterns = null,
    bool RequireSameOriginAsInitial = false,
    bool PreferPipe = true,
    bool FallbackToLoopbackPort = false,
    bool Headless = false,
    int StartupTimeoutMs = 10000,
    string? ExpectedPhysicalExecutablePath = null,
    string? ExpectedSha256 = null,
    bool RequireStandardInstallLocation = true);

public sealed record LaunchManagedResult(
    string SessionId,
    int BrowserPid,
    long BrowserProcessStartTimeUtcTicks,
    string ProfileDirectory,
    string TransportMode,
    int? LoopbackPort,
    bool MayAffectForeground,
    bool CountsAgainstZeroIntrusion,
    IReadOnlyList<string> AllowedOrigins,
    IReadOnlyList<string> AllowedHostPatterns,
    string? InitialUrl = null,
    string? Detail = null,
    ScreenRect? ExpectedWindowBounds = null);

public sealed record CloseManagedPayload(string SessionId);

public sealed record CloseManagedResult(
    string SessionId,
    bool Closed,
    string? Detail = null);

public sealed record ManagedBrowserActionPayload(
    string SessionId,
    WindowIdentity Target,
    ActionKind Action,
    string? TextValue = null,
    string? TextMode = null,
    string? CssSelector = null,
    string? TargetUrl = null,
    FrameGeometry? FrameGeometry = null,
    FramePx? FramePoint = null,
    ScreenPx? ScreenPoint = null,
    string? ExpectCondition = null,
    long MainWindowHwnd = 0,
    bool PreflightInspectOnly = false,
    string? ExpectedTargetFingerprint = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(ObserveTreePayload))]
[JsonSerializable(typeof(ElementSnapshotSummary))]
[JsonSerializable(typeof(ExecuteActionPayload))]
[JsonSerializable(typeof(OperationResult))]
[JsonSerializable(typeof(WaitForPayload))]
[JsonSerializable(typeof(WaitForResult))]
[JsonSerializable(typeof(PingResult))]
[JsonSerializable(typeof(WindowIdentity))]
[JsonSerializable(typeof(CaptureFramePayload))]
[JsonSerializable(typeof(CaptureFrameResult))]
[JsonSerializable(typeof(RunOcrPayload))]
[JsonSerializable(typeof(OcrLinePayload))]
[JsonSerializable(typeof(OcrBoundTargetPayload))]
[JsonSerializable(typeof(RunOcrResult))]
[JsonSerializable(typeof(ObserveSomPayload))]
[JsonSerializable(typeof(ObserveSomResult))]
[JsonSerializable(typeof(WindowProfile))]
[JsonSerializable(typeof(WindowSummary))]
[JsonSerializable(typeof(GuardEventRecord))]
[JsonSerializable(typeof(FlowStepReceipt))]
[JsonSerializable(typeof(OperationLedgerEntry))]
[JsonSerializable(typeof(CapabilityMatrixDocument))]
[JsonSerializable(typeof(List<WindowSummary>))]
[JsonSerializable(typeof(LaunchManagedPayload))]
[JsonSerializable(typeof(LaunchManagedResult))]
[JsonSerializable(typeof(CloseManagedPayload))]
[JsonSerializable(typeof(CloseManagedResult))]
[JsonSerializable(typeof(ManagedBrowserActionPayload))]
[JsonSerializable(typeof(SomMarkEntry))]
[JsonSerializable(typeof(VisualDeltaReport))]
[JsonSerializable(typeof(BatchActionStep))]
[JsonSerializable(typeof(ExecuteActionBatchPayload))]
[JsonSerializable(typeof(ExecuteActionBatchResult))]
public sealed partial class PhantomWinJsonContext : JsonSerializerContext
{
}
