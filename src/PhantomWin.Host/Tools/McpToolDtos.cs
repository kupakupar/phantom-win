using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Host.Tools;

internal sealed record ListWindowsResponse(IReadOnlyList<WindowSummary> Windows);

internal sealed record ErrorProfileResponse(
    OperationStatus Status,
    ErrorCode Reason,
    string? WindowRef,
    string Message);

internal sealed record RedactedWindowProfileResponse(
    WindowRef WindowRef,
    string ExeName,
    string ExePath,
    string? ExeVersion,
    string Title,
    string ClassName,
    WindowFramework Framework,
    int MonitorDpi,
    DpiAwarenessKind Awareness,
    WindowVisualState State,
    bool CaptureProtected,
    AuthorizationScope AuthorizedScope,
    bool AllowCapture,
    bool AllowUnverified,
    IReadOnlyList<AdmissionKey> AdmittedActions,
    IReadOnlyList<AdmissionKey> LearnedUnsafe,
    bool IsManagedBrowser = false,
    bool AllowBackgroundClick = false);

internal sealed record ManagedBrowserSessionSummary(
    string SessionId,
    string? WindowRef,
    string ExeName,
    string TransportMode,
    int? LoopbackPort,
    IReadOnlyList<string> AllowedOrigins,
    IReadOnlyList<string> AllowedHostPatterns,
    string? InitialUrl);

internal sealed record LaunchManagedToolResponse(
    OperationStatus Status,
    ErrorCode Reason,
    string OperationId,
    string Mode,
    bool Dispatched,
    bool MayAffectForeground,
    bool CountsAgainstZeroIntrusion,
    string? SessionId,
    string? WindowRef,
    string? ExeName,
    string? TransportMode,
    int? LoopbackPort,
    IReadOnlyList<ManagedBrowserSessionSummary>? Sessions,
    string? Detail);

internal sealed record ObserveToolResponse(
    OperationStatus Status,
    ErrorCode Reason,
    string OperationId,
    WindowRef? WindowRef,
    string Mode,
    string UntrustedBanner,
    ElementSnapshotSummary? Snapshot,
    string? Detail,
    string? FrameId = null,
    BorderStatus? Border = null,
    FrameTrust? FrameTrust = null,
    FrameGeometry? Geometry = null,
    string? FrameHash = null,
    string? ImageBase64Png = null,
    UntrustedVisionPayload? Untrusted = null,
    bool? ImageAttached = null,
    int? ImageWidth = null,
    int? ImageHeight = null,
    double? ImageScale = null,
    IReadOnlyList<SomMarkEntry>? Marks = null);

internal sealed record ActToolResponse(
    OperationEnvelope Envelope,
    bool Dispatched,
    bool Confirmed,
    string? Tier,
    GuardVerdict Guard,
    string? Postcondition,
    string? ConfirmToken,
    IReadOnlyList<GuardEventRecord>? GuardEvents,
    IReadOnlyList<ObservedElement>? Candidates,
    IReadOnlyList<WindowSummary>? SpawnedWindows = null,
    VisualDeltaReport? VisualDelta = null,
    bool? AfterImageAttached = null);

internal sealed record WaitForToolResponse(
    OperationStatus Status,
    ErrorCode Reason,
    string OperationId,
    WindowRef? WindowRef,
    WaitForResult? Result);

internal sealed record OperationStatusMissingResponse(
    bool Found,
    string OperationId,
    ErrorCode Reason,
    bool GlobalFrozen,
    string Message);

internal sealed record UntrustedVisionPayload(
    string Note,
    string? SnapshotId = null,
    string? LanguageTag = null,
    string? FullText = null,
    bool? UsedTiling = null,
    int? TileCount = null,
    bool? UsedSmallTextUpscale = null,
    int? UpscaledRegionCount = null,
    IReadOnlyList<OcrLinePayload>? Lines = null,
    IReadOnlyList<OcrBoundTargetPayload>? Targets = null);

internal sealed record LaunchAppToolResponse(
    OperationStatus Status,
    ErrorCode Reason,
    string OperationId,
    WindowRef? WindowRef,
    WindowSummary? Window,
    int? Pid,
    string? LaunchedPath,
    bool ReusedExisting,
    double ElapsedMs,
    string? Detail);
