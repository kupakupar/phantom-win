using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Core.Geometry;

namespace PhantomWin.Adapters.Chromium.Geometry;

/// <summary>浏览器视口 CSS 像素坐标（相对当前文档可视区域左上角，支持浮点精度）。</summary>
public readonly record struct CssPx(double X, double Y);

/// <summary>浏览器视口 CSS 矩形区域。</summary>
public readonly record struct CssRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
    public bool IsEmpty => Width <= 0.0 || Height <= 0.0;
    public CssPx Center => new(Left + (Width / 2.0), Top + (Height / 2.0));
}

/// <summary>
/// Chromium / WebView2 视口几何参数：
/// 有效缩放倍率 <c>EffectiveScale = DevicePixelRatio * PageZoom</c>。
/// </summary>
public sealed record ChromiumViewportMetrics(
    double DevicePixelRatio,
    double PageZoom,
    PixelSize ViewportClientSize,
    ClientPx ViewportOriginInClient = default,
    CssPx VisualViewportOffsetCss = default)
{
    public double EffectiveScale => DevicePixelRatio * PageZoom;

    public double CssViewportWidth => ViewportClientSize.Width / EffectiveScale;

    public double CssViewportHeight => ViewportClientSize.Height / EffectiveScale;
}

/// <summary>
/// 在窗口 <see cref="FramePx"/> / <see cref="ClientPx"/> 与 Chromium 视口 CSS 像素 (<see cref="CssPx"/>)
/// 之间执行基于 <c>devicePixelRatio</c> 与 <c>pageZoom</c> 的双向精准换算及边界校验。
/// </summary>
public static class ViewportCssCoordinateConverter
{
    /// <summary>校验视口度量参数合法性。</summary>
    public static void ValidateMetrics(ChromiumViewportMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ValidatePositiveFinite(metrics.DevicePixelRatio, nameof(metrics.DevicePixelRatio));
        ValidatePositiveFinite(metrics.PageZoom, nameof(metrics.PageZoom));
        ValidatePositiveFinite(metrics.EffectiveScale, nameof(metrics.EffectiveScale));

        if (metrics.ViewportClientSize.Width <= 0 || metrics.ViewportClientSize.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(metrics.ViewportClientSize),
                metrics.ViewportClientSize,
                "视口客户区宽高必须为正整数。");
        }

        ValidateFinitePoint(metrics.VisualViewportOffsetCss, nameof(metrics.VisualViewportOffsetCss));
    }

    /// <summary>判断客户区坐标是否位于当前 Web 视口边界内（半开区间 <c>[origin, origin + size)</c>）。</summary>
    public static bool IsWithinViewportBounds(ClientPx client, ChromiumViewportMetrics metrics)
    {
        ValidateMetrics(metrics);
        int relX = client.X - metrics.ViewportOriginInClient.X;
        int relY = client.Y - metrics.ViewportOriginInClient.Y;
        return relX >= 0 &&
               relX < metrics.ViewportClientSize.Width &&
               relY >= 0 &&
               relY < metrics.ViewportClientSize.Height;
    }

    /// <summary>判断 CSS 坐标是否位于当前可视化视口边界内。</summary>
    public static bool IsWithinViewportBounds(CssPx css, ChromiumViewportMetrics metrics)
    {
        ValidateMetrics(metrics);
        if (!IsFinite(css.X) || !IsFinite(css.Y))
        {
            return false;
        }

        double relX = css.X - metrics.VisualViewportOffsetCss.X;
        double relY = css.Y - metrics.VisualViewportOffsetCss.Y;
        return relX >= 0.0 &&
               relX < metrics.CssViewportWidth &&
               relY >= 0.0 &&
               relY < metrics.CssViewportHeight;
    }

    /// <summary>将客户区物理像素坐标换算为视口 CSS 像素坐标，并校验是否越出视口边界。</summary>
    public static bool TryClientToCss(
        ClientPx client,
        ChromiumViewportMetrics metrics,
        out CssPx css,
        out ErrorCode error)
    {
        ValidateMetrics(metrics);

        if (!IsWithinViewportBounds(client, metrics))
        {
            css = default;
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            return false;
        }

        css = ClientToCssUnchecked(client, metrics);
        error = ErrorCode.None;
        return true;
    }

    /// <summary>将客户区物理像素坐标换算为视口 CSS 像素坐标（越界抛出 <see cref="ArgumentOutOfRangeException"/>）。</summary>
    public static CssPx ClientToCss(ClientPx client, ChromiumViewportMetrics metrics)
    {
        ValidateMetrics(metrics);
        if (!IsWithinViewportBounds(client, metrics))
        {
            throw new ArgumentOutOfRangeException(
                nameof(client),
                client,
                $"客户区坐标 ({client.X}, {client.Y}) 超出视口范围。");
        }

        return ClientToCssUnchecked(client, metrics);
    }

    /// <summary>将视口 CSS 像素坐标换算为客户区物理像素坐标，并校验边界。</summary>
    public static bool TryCssToClient(
        CssPx css,
        ChromiumViewportMetrics metrics,
        out ClientPx client,
        out ErrorCode error)
    {
        ValidateMetrics(metrics);

        if (!IsWithinViewportBounds(css, metrics))
        {
            client = default;
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            return false;
        }

        client = CssToClientClampedOrChecked(css, metrics);
        error = ErrorCode.None;
        return true;
    }

    /// <summary>将视口 CSS 像素坐标换算为客户区物理像素坐标（越界抛出 <see cref="ArgumentOutOfRangeException"/>）。</summary>
    public static ClientPx CssToClient(CssPx css, ChromiumViewportMetrics metrics)
    {
        ValidateMetrics(metrics);
        ValidateFinitePoint(css, nameof(css));

        if (!IsWithinViewportBounds(css, metrics))
        {
            throw new ArgumentOutOfRangeException(
                nameof(css),
                css,
                $"视口 CSS 坐标 ({css.X}, {css.Y}) 超出可视区域。");
        }

        return CssToClientClampedOrChecked(css, metrics);
    }

    /// <summary>将 WGC 帧像素坐标经客户区坐标换算为视口 CSS 像素坐标并校验视口边界。</summary>
    public static bool TryFrameToCss(
        FramePx frame,
        FrameGeometry frameGeometry,
        ChromiumViewportMetrics viewportMetrics,
        out CssPx css,
        out ErrorCode error)
    {
        ArgumentNullException.ThrowIfNull(frameGeometry);
        ValidateMetrics(viewportMetrics);

        ClientPx client = CoordinateConverter.FrameToClient(frame, frameGeometry);
        return TryClientToCss(client, viewportMetrics, out css, out error);
    }

    /// <summary>将 WGC 帧像素坐标换算为视口 CSS 像素坐标（越界抛出 <see cref="ArgumentOutOfRangeException"/>）。</summary>
    public static CssPx FrameToCss(
        FramePx frame,
        FrameGeometry frameGeometry,
        ChromiumViewportMetrics viewportMetrics)
    {
        ArgumentNullException.ThrowIfNull(frameGeometry);
        ClientPx client = CoordinateConverter.FrameToClient(frame, frameGeometry);
        return ClientToCss(client, viewportMetrics);
    }

    /// <summary>将视口 CSS 像素坐标换算为 WGC 帧像素坐标并校验视口边界。</summary>
    public static bool TryCssToFrame(
        CssPx css,
        FrameGeometry frameGeometry,
        ChromiumViewportMetrics viewportMetrics,
        out FramePx frame,
        out ErrorCode error)
    {
        ArgumentNullException.ThrowIfNull(frameGeometry);
        if (!TryCssToClient(css, viewportMetrics, out ClientPx client, out error))
        {
            frame = default;
            return false;
        }

        frame = CoordinateConverter.ClientToFrame(client, frameGeometry);
        error = ErrorCode.None;
        return true;
    }

    /// <summary>将视口 CSS 像素坐标换算为 WGC 帧像素坐标（越界抛出 <see cref="ArgumentOutOfRangeException"/>）。</summary>
    public static FramePx CssToFrame(
        CssPx css,
        FrameGeometry frameGeometry,
        ChromiumViewportMetrics viewportMetrics)
    {
        ArgumentNullException.ThrowIfNull(frameGeometry);
        ClientPx client = CssToClient(css, viewportMetrics);
        return CoordinateConverter.ClientToFrame(client, frameGeometry);
    }

    /// <summary>将客户区矩形换算为视口 CSS 矩形（允许边缘与视口宽高相等并做视口内裁剪校验）。</summary>
    public static CssRect ClientRectToCssRect(ClientRect rect, ChromiumViewportMetrics metrics)
    {
        ValidateMetrics(metrics);
        if (rect.IsEmpty)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "客户区矩形不能为空。");
        }

        int minX = metrics.ViewportOriginInClient.X;
        int minY = metrics.ViewportOriginInClient.Y;
        int maxX = minX + metrics.ViewportClientSize.Width;
        int maxY = minY + metrics.ViewportClientSize.Height;

        if (rect.Left < minX || rect.Top < minY || rect.Right > maxX || rect.Bottom > maxY)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "客户区矩形超出视口范围。");
        }

        CssPx topLeft = ClientToCssUnchecked(rect.TopLeft, metrics);
        CssPx bottomRight = ClientToCssUnchecked(rect.BottomRight, metrics);
        return new CssRect(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
    }

    /// <summary>将视口 CSS 矩形换算为客户区物理像素矩形并校验边界。</summary>
    public static ClientRect CssRectToClientRect(CssRect rect, ChromiumViewportMetrics metrics)
    {
        ValidateMetrics(metrics);
        if (rect.IsEmpty)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "CSS 矩形不能为空。");
        }

        ValidateFinitePoint(new CssPx(rect.Left, rect.Top), nameof(rect));
        ValidateFinitePoint(new CssPx(rect.Right, rect.Bottom), nameof(rect));

        double minX = metrics.VisualViewportOffsetCss.X;
        double minY = metrics.VisualViewportOffsetCss.Y;
        double maxX = minX + metrics.CssViewportWidth;
        double maxY = minY + metrics.CssViewportHeight;
        const double epsilon = 1e-6;

        if (rect.Left < minX - epsilon ||
            rect.Top < minY - epsilon ||
            rect.Right > maxX + epsilon ||
            rect.Bottom > maxY + epsilon)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "CSS 矩形超出视口范围。");
        }

        int left = RoundToInt(metrics.ViewportOriginInClient.X + ((rect.Left - metrics.VisualViewportOffsetCss.X) * metrics.EffectiveScale));
        int top = RoundToInt(metrics.ViewportOriginInClient.Y + ((rect.Top - metrics.VisualViewportOffsetCss.Y) * metrics.EffectiveScale));
        int right = RoundToInt(metrics.ViewportOriginInClient.X + ((rect.Right - metrics.VisualViewportOffsetCss.X) * metrics.EffectiveScale));
        int bottom = RoundToInt(metrics.ViewportOriginInClient.Y + ((rect.Bottom - metrics.VisualViewportOffsetCss.Y) * metrics.EffectiveScale));
        return new ClientRect(left, top, right, bottom);
    }

    private static CssPx ClientToCssUnchecked(ClientPx client, ChromiumViewportMetrics metrics)
    {
        double scale = metrics.EffectiveScale;
        double cssX = ((client.X - metrics.ViewportOriginInClient.X) / scale) + metrics.VisualViewportOffsetCss.X;
        double cssY = ((client.Y - metrics.ViewportOriginInClient.Y) / scale) + metrics.VisualViewportOffsetCss.Y;
        return new CssPx(cssX, cssY);
    }

    private static ClientPx CssToClientClampedOrChecked(CssPx css, ChromiumViewportMetrics metrics)
    {
        double scale = metrics.EffectiveScale;
        double rawX = metrics.ViewportOriginInClient.X + ((css.X - metrics.VisualViewportOffsetCss.X) * scale);
        double rawY = metrics.ViewportOriginInClient.Y + ((css.Y - metrics.VisualViewportOffsetCss.Y) * scale);

        int clientX = RoundToInt(rawX);
        int clientY = RoundToInt(rawY);

        // 对合法处于 [0, CssWidth) 尾端的浮点坐标做 1px 上界钳位，避免舍入落到 Width 像素之外。
        int maxX = metrics.ViewportOriginInClient.X + metrics.ViewportClientSize.Width - 1;
        int maxY = metrics.ViewportOriginInClient.Y + metrics.ViewportClientSize.Height - 1;
        clientX = Math.Clamp(clientX, metrics.ViewportOriginInClient.X, maxX);
        clientY = Math.Clamp(clientY, metrics.ViewportOriginInClient.Y, maxY);

        return new ClientPx(clientX, clientY);
    }

    private static int RoundToInt(double value)
    {
        double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        if (double.IsNaN(rounded) || rounded < int.MinValue || rounded > int.MaxValue)
        {
            throw new OverflowException($"坐标换算结果超出 Int32 范围: {value}");
        }

        return (int)rounded;
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static void ValidatePositiveFinite(double value, string paramName)
    {
        if (!IsFinite(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "缩放或 DPR 参数必须为有限正数。");
        }
    }

    private static void ValidateFinitePoint(CssPx point, string paramName)
    {
        if (!IsFinite(point.X) || !IsFinite(point.Y))
        {
            throw new ArgumentOutOfRangeException(paramName, point, "CSS 坐标必须为有限数值。");
        }
    }
}
