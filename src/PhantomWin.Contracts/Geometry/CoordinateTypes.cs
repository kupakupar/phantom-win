using PhantomWin.Contracts.Identity;

namespace PhantomWin.Contracts.Geometry;

/// <summary>虚拟桌面物理屏幕像素坐标（可为负值，UIA 边界规范坐标系）。</summary>
public readonly record struct ScreenPx(int X, int Y);

/// <summary>WGC 帧像素坐标（原点为 DWMWA_EXTENDED_FRAME_BOUNDS 左上角）。</summary>
public readonly record struct FramePx(int X, int Y);

/// <summary>目标窗口客户区物理像素坐标（原点为 ClientToScreen(0, 0)）。</summary>
public readonly record struct ClientPx(int X, int Y);

/// <summary>发往目标窗口消息队列的逻辑坐标（按目标 HWND 的 DPI 感知模式换算）。</summary>
public readonly record struct TargetLogical(int X, int Y);

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

public readonly record struct PixelSize(int Width, int Height);

public sealed record FrameGeometry(
    string FrameId,
    WindowRef WindowRef,
    long GeometryVersion,
    ScreenRect ExtFrameBounds,
    ScreenPx ClientOrigin,
    PixelSize ContentSize,
    FramePx CropOrigin,
    double Scale,
    int MonitorDpi,
    int SystemDpi,
    DpiAwarenessKind TargetAwareness);
