using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;

namespace PhantomWin.Core.Geometry;

/// <summary>目标窗口客户区物理像素矩形（原点为 ClientToScreen(0, 0)）。</summary>
public readonly record struct ClientRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public ClientPx TopLeft => new(Left, Top);
    public ClientPx BottomRight => new(Right, Bottom);
    public ClientPx Center => new(
        CoordinateConverter.RoundToInt(Left + (Width / 2.0)),
        CoordinateConverter.RoundToInt(Top + (Height / 2.0)));
    public PixelSize Size => new(Math.Max(0, Width), Math.Max(0, Height));
}

/// <summary>
/// 在 <see cref="ScreenPx"/>、<see cref="FramePx"/>、<see cref="ClientPx"/> 与 <see cref="TargetLogical"/>
/// 四种强类型坐标系之间执行精确转换。
/// </summary>
public static class CoordinateConverter
{
    private const double StandardDpi = 96.0;

    public static ClientPx ScreenToClient(ScreenPx screen, ScreenPx clientOrigin) =>
        new(screen.X - clientOrigin.X, screen.Y - clientOrigin.Y);

    public static ClientPx ScreenToClient(ScreenPx screen, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ScreenToClient(screen, geometry.ClientOrigin);
    }

    public static ScreenPx ClientToScreen(ClientPx client, ScreenPx clientOrigin) =>
        new(clientOrigin.X + client.X, clientOrigin.Y + client.Y);

    public static ScreenPx ClientToScreen(ClientPx client, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ClientToScreen(client, geometry.ClientOrigin);
    }

    public static ScreenPx FrameToScreen(FramePx frame, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ValidateScale(geometry.Scale);

        double physicalX = geometry.ExtFrameBounds.Left + geometry.CropOrigin.X + (frame.X / geometry.Scale);
        double physicalY = geometry.ExtFrameBounds.Top + geometry.CropOrigin.Y + (frame.Y / geometry.Scale);
        return new ScreenPx(RoundToInt(physicalX), RoundToInt(physicalY));
    }

    public static FramePx ScreenToFrame(ScreenPx screen, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ValidateScale(geometry.Scale);

        double frameX = ((double)screen.X - geometry.ExtFrameBounds.Left - geometry.CropOrigin.X) * geometry.Scale;
        double frameY = ((double)screen.Y - geometry.ExtFrameBounds.Top - geometry.CropOrigin.Y) * geometry.Scale;
        return new FramePx(RoundToInt(frameX), RoundToInt(frameY));
    }

    public static ClientPx FrameToClient(FramePx frame, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ScreenToClient(FrameToScreen(frame, geometry), geometry.ClientOrigin);
    }

    public static FramePx ClientToFrame(ClientPx client, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ScreenToFrame(ClientToScreen(client, geometry.ClientOrigin), geometry);
    }

    public static TargetLogical ClientToTargetLogical(
        ClientPx client,
        int monitorDpi,
        int systemDpi,
        DpiAwarenessKind awareness)
    {
        ValidateDpi(monitorDpi, nameof(monitorDpi));

        switch (awareness)
        {
            case DpiAwarenessKind.PerMonitorV1:
            case DpiAwarenessKind.PerMonitorV2:
                return new TargetLogical(client.X, client.Y);

            case DpiAwarenessKind.SystemAware:
                ValidateDpi(systemDpi, nameof(systemDpi));
                return new TargetLogical(
                    RoundToInt((double)client.X * systemDpi / monitorDpi),
                    RoundToInt((double)client.Y * systemDpi / monitorDpi));

            case DpiAwarenessKind.Unaware:
                return new TargetLogical(
                    RoundToInt((double)client.X * StandardDpi / monitorDpi),
                    RoundToInt((double)client.Y * StandardDpi / monitorDpi));

            default:
                throw new ArgumentOutOfRangeException(nameof(awareness), awareness, "不支持的 DPI 感知模式。");
        }
    }

    public static TargetLogical ClientToTargetLogical(ClientPx client, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ClientToTargetLogical(client, geometry.MonitorDpi, geometry.SystemDpi, geometry.TargetAwareness);
    }

    public static ClientPx TargetLogicalToClient(
        TargetLogical logical,
        int monitorDpi,
        int systemDpi,
        DpiAwarenessKind awareness)
    {
        ValidateDpi(monitorDpi, nameof(monitorDpi));

        switch (awareness)
        {
            case DpiAwarenessKind.PerMonitorV1:
            case DpiAwarenessKind.PerMonitorV2:
                return new ClientPx(logical.X, logical.Y);

            case DpiAwarenessKind.SystemAware:
                ValidateDpi(systemDpi, nameof(systemDpi));
                return new ClientPx(
                    RoundToInt((double)logical.X * monitorDpi / systemDpi),
                    RoundToInt((double)logical.Y * monitorDpi / systemDpi));

            case DpiAwarenessKind.Unaware:
                return new ClientPx(
                    RoundToInt((double)logical.X * monitorDpi / StandardDpi),
                    RoundToInt((double)logical.Y * monitorDpi / StandardDpi));

            default:
                throw new ArgumentOutOfRangeException(nameof(awareness), awareness, "不支持的 DPI 感知模式。");
        }
    }

    public static ClientPx TargetLogicalToClient(TargetLogical logical, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return TargetLogicalToClient(logical, geometry.MonitorDpi, geometry.SystemDpi, geometry.TargetAwareness);
    }

    public static TargetLogical ScreenToTargetLogical(ScreenPx screen, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ClientToTargetLogical(ScreenToClient(screen, geometry.ClientOrigin), geometry);
    }

    public static ScreenPx TargetLogicalToScreen(TargetLogical logical, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ClientToScreen(TargetLogicalToClient(logical, geometry), geometry.ClientOrigin);
    }

    public static ClientRect ScreenRectToClient(ScreenRect screenRect, ScreenPx clientOrigin) =>
        new(
            screenRect.Left - clientOrigin.X,
            screenRect.Top - clientOrigin.Y,
            screenRect.Right - clientOrigin.X,
            screenRect.Bottom - clientOrigin.Y);

    public static ClientRect ScreenRectToClient(ScreenRect screenRect, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ScreenRectToClient(screenRect, geometry.ClientOrigin);
    }

    public static ScreenRect ClientRectToScreen(ClientRect clientRect, ScreenPx clientOrigin) =>
        new(
            clientOrigin.X + clientRect.Left,
            clientOrigin.Y + clientRect.Top,
            clientOrigin.X + clientRect.Right,
            clientOrigin.Y + clientRect.Bottom);

    /// <summary>
    /// 计算客户区原点相对扩展边框左上角 (<c>DWMWA_EXTENDED_FRAME_BOUNDS</c>) 的未缩放像素偏移量。
    /// </summary>
    public static FramePx ComputeExtendedFrameClientOffset(ScreenRect extFrameBounds, ScreenPx clientOrigin) =>
        new(clientOrigin.X - extFrameBounds.Left, clientOrigin.Y - extFrameBounds.Top);

    public static FramePx ComputeExtendedFrameClientOffset(FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return ComputeExtendedFrameClientOffset(geometry.ExtFrameBounds, geometry.ClientOrigin);
    }

    internal static int RoundToInt(double value)
    {
        double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        if (double.IsNaN(rounded) || rounded < int.MinValue || rounded > int.MaxValue)
        {
            throw new OverflowException($"坐标转换结果超出 Int32 范围: {value}");
        }

        return (int)rounded;
    }

    private static void ValidateScale(double scale)
    {
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "缩放比例必须为有限正数。");
        }
    }

    private static void ValidateDpi(int dpi, string paramName)
    {
        if (dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, dpi, "DPI 必须为正整数。");
        }
    }
}
