using System.Text.Json.Serialization;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Probe.Matrix;

public sealed record ReadyBoundsDto(int Left, int Top, int Right, int Bottom);

public sealed record ReadyPointDto(int X, int Y);

public sealed record ReadySizeDto(int Width, int Height);

public sealed record ReadyRectDto(int X, int Y, int Width, int Height);

public sealed record CanvasMarkerDto(string Name, ReadyRectDto ClientRect, ReadyRectDto ScreenRect);

public sealed record CanvasExpectedTextDto(string Text, ReadyRectDto ClientRect, ReadyRectDto ScreenRect);

public sealed record ReadyFilePayload(
    int Pid,
    long Hwnd,
    string Title,
    ReadyBoundsDto Bounds,
    ReadyPointDto ClientOrigin,
    int Dpi,
    string Behavior,
    ReadySizeDto? ClientSize = null,
    IReadOnlyList<CanvasMarkerDto>? Markers = null,
    IReadOnlyList<CanvasExpectedTextDto>? ExpectedTexts = null);

public sealed record SentinelEventDto(
    string TsUtc,
    long MonoUs,
    string Msg,
    long Hwnd);

public sealed record OcrCheckOutput(
    bool EngineCreated,
    bool IsZhHansSupported,
    uint MaxImageDimension,
    string FrameSource,
    int ImageWidth,
    int ImageHeight,
    string RecognizedText,
    bool ContainsExpectedChinese,
    bool ContainsExpectedAscii,
    double DurationMs,
    string? ErrorMessage);

public sealed record MatrixOptions(
    string OutDir,
    string? SelfContainedExe = null,
    bool SkipSelfContainedPublish = false);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(ReadyFilePayload))]
[JsonSerializable(typeof(SentinelEventDto))]
[JsonSerializable(typeof(OcrCheckOutput))]
internal sealed partial class ProbeLocalJsonContext : JsonSerializerContext
{
}
