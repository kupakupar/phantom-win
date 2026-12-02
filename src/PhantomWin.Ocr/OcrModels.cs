using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Ocr;

/// <summary>
/// OCR 引擎与视觉绑定流程的结构化异常，携带规范 <see cref="ErrorCode"/> 语义。
/// </summary>
public sealed class OcrOperationException : Exception
{
    public OcrOperationException(
        ErrorCode errorCode,
        string message,
        string? languageTag = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        LanguageTag = languageTag;
    }

    public ErrorCode ErrorCode { get; }

    public string? LanguageTag { get; }
}

/// <summary>
/// 语言探测结果。
/// </summary>
public sealed record OcrLanguageProbeResult(
    string LanguageTag,
    bool IsWellFormed,
    bool IsSupported,
    bool EngineAvailable,
    int MaxImageDimension,
    ErrorCode ErrorCode,
    string? Detail);

/// <summary>
/// Windows.Media.Ocr 引擎配置项。
/// </summary>
public sealed record WindowsMediaOcrOptions(
    string DefaultLanguageTag = WindowsMediaOcrEngine.DefaultLanguageTag,
    bool EnableAutoSmallTextUpscale = true,
    bool ForceUpscale2x = false,
    int SmallLineHeightThresholdPx = 22,
    int TileOverlapPx = 160,
    int? MaxImageDimensionOverride = null);

/// <summary>
/// 携带窗口状态与抓屏信任度的 OCR 识别输入上下文。
/// </summary>
public sealed record OcrInputState(
    WindowVisualState VisualState = WindowVisualState.Visible,
    bool CaptureProtected = false,
    FrameTrust FrameTrust = FrameTrust.Trusted,
    string? LanguageTag = null,
    bool? EnableAutoSmallTextUpscale = null,
    bool ForceUpscale2x = false);

/// <summary>
/// 单词级 OCR 识别结果（原图 FramePx 坐标系）。
/// </summary>
public sealed record OcrWordHit(
    string Text,
    FramePx TopLeft,
    FramePx BottomRight,
    bool WasUpscaled2x = false)
{
    public int Width => Math.Max(0, BottomRight.X - TopLeft.X);
    public int Height => Math.Max(0, BottomRight.Y - TopLeft.Y);
    public FramePx Center => new(
        OcrMath.RoundToInt((TopLeft.X + BottomRight.X) / 2.0),
        OcrMath.RoundToInt((TopLeft.Y + BottomRight.Y) / 2.0));
}

/// <summary>
/// 行级 OCR 识别结果（原图 FramePx 坐标系）。
/// </summary>
public sealed record OcrLineHit(
    string Text,
    string RawText,
    FramePx TopLeft,
    FramePx BottomRight,
    IReadOnlyList<OcrWordHit> Words,
    bool WasUpscaled2x = false)
{
    public int Width => Math.Max(0, BottomRight.X - TopLeft.X);
    public int Height => Math.Max(0, BottomRight.Y - TopLeft.Y);
    public FramePx Center => new(
        OcrMath.RoundToInt((TopLeft.X + BottomRight.X) / 2.0),
        OcrMath.RoundToInt((TopLeft.Y + BottomRight.Y) / 2.0));

    public (string Text, FramePx TopLeft, FramePx BottomRight) ToContractTuple() =>
        (Text, TopLeft, BottomRight);
}

/// <summary>
/// 完整 OCR 识别响应（含切块、小字放大、信任度与耗时遥测）。
/// </summary>
public sealed record OcrRecognitionResult(
    string LanguageTag,
    string NormalizedFullText,
    string RawFullText,
    IReadOnlyList<OcrLineHit> Lines,
    int ImageWidth,
    int ImageHeight,
    bool UsedTiling,
    int TileCount,
    bool UsedSmallTextUpscale,
    int UpscaledRegionCount,
    FrameTrust FrameTrust,
    double ElapsedMs)
{
    public bool IsActionableTrust => FrameTrust == FrameTrust.Trusted;

    public IReadOnlyList<(string Text, FramePx TopLeft, FramePx BottomRight)> ToContractLines()
    {
        if (Lines.Count == 0)
        {
            return Array.Empty<(string Text, FramePx TopLeft, FramePx BottomRight)>();
        }

        var result = new (string Text, FramePx TopLeft, FramePx BottomRight)[Lines.Count];
        for (int i = 0; i < Lines.Count; i++)
        {
            result[i] = Lines[i].ToContractTuple();
        }

        return result;
    }
}

/// <summary>
/// 经过 FrameGeometry 精确换算的 OCR 区域多坐标系投影。
/// </summary>
public sealed record MappedOcrRegion(
    string NormalizedText,
    FramePx FrameTopLeft,
    FramePx FrameBottomRight,
    FramePx FrameCenter,
    ScreenRect ScreenBounds,
    ScreenPx ScreenCenter,
    ClientPx ClientCenter,
    TargetLogical TargetLogicalCenter,
    FrameGeometry Geometry);

/// <summary>
/// 根据物理屏幕坐标执行只读 UIA ElementFromPoint 查询的异步委托（须在专用 UIA 线程上串行化执行）。
/// </summary>
public delegate Task<ObservedElement?> UiaElementFromPointAsync(ScreenPx screenPoint, CancellationToken ct);

/// <summary>
/// 实时 UIA 点位探测状态，用于区分“真正空白”与“跨进程/跨窗/被快照截断/歧义”拒收原因。
/// </summary>
public enum UiaPointProbeStatus
{
    Empty = 0,
    Hit = 1,
    OutOfSnapshot = 2,
    CrossWindowOrProcess = 3,
    Ambiguous = 4,
    ProbeFailed = 5
}

/// <summary>
/// 带有明确拒收分类的实时 UIA 点位探测结果。
/// </summary>
public sealed record UiaPointProbeResult(
    UiaPointProbeStatus Status,
    ObservedElement? Element = null,
    string? Diagnostic = null);

/// <summary>
/// 带显式探测状态的高精度只读 UIA 点位探测委托，防止跨控件侧探针被静默当成 null 丢弃。
/// </summary>
public delegate Task<UiaPointProbeResult> UiaDetailedPointProbeAsync(ScreenPx screenPoint, CancellationToken ct);

/// <summary>
/// 批量只读 UIA 点位探测委托：将多组屏幕坐标打包为单次 MTA 线程切换与共享状态校验，消除 N+1 跨线程往返。
/// 返回列表长度与顺序必须与 <paramref name="screenPoints"/> 一一对应。
/// </summary>
public delegate Task<IReadOnlyList<UiaPointProbeResult>> UiaBatchDetailedPointProbeAsync(
    IReadOnlyList<ScreenPx> screenPoints,
    CancellationToken ct);

/// <summary>
/// OCR 到 UIA 可操作元素绑定的拒收原因。
/// </summary>
public enum OcrBindingRejectionReason
{
    None = 0,
    InvalidOcrRegion = 1,
    UntrustedFrame = 2,
    StaleWindowGeneration = 3,
    NoUiaMatch = 4,
    MultipleOverlappingCandidates = 5,
    TextMismatch = 6,
    TextAmbiguity = 7,
    DuplicateOcrResult = 8,
    NotInteractiveElement = 9,
    SensitivePasswordTarget = 10,
    ElementDisabled = 11,
    ElementOffscreen = 12
}

/// <summary>
/// OCR 到 UIA 元素交叉确认配置。
/// </summary>
public sealed record OcrBindingOptions(
    bool RequireTextCrossConfirmation = true,
    bool AllowEmptyUiaName = false,
    bool RejectDuplicateTargetClaims = true,
    double MinTextCoverageRatio = 0.65,
    int BoundsHitTolerancePx = 1,
    int MultiProbeMinWidthPx = 24);

/// <summary>
/// OCR 视觉识别结果与 UIA 可交互元素的强类型交叉确认绑定结果。
/// 仅当 <see cref="IsActionable"/> 为 true 且 <see cref="Target"/> 非空时才允许转为语义操作目标。
/// </summary>
public sealed record OcrBoundTarget(
    bool IsActionable,
    ErrorCode ErrorCode,
    OcrBindingRejectionReason RejectionReason,
    string? DiagnosticMessage,
    MappedOcrRegion Region,
    ObservedElement? Target,
    IReadOnlyList<ObservedElement> OverlappingCandidates);

internal static class OcrMath
{
    internal static int RoundToInt(double value) =>
        (int)Math.Round(value, MidpointRounding.AwayFromZero);
}
