using PhantomWin.Adapters.Chromium.Geometry;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using Xunit;

namespace PhantomWin.Tests.Chromium;

public sealed class ViewportCssCoordinateConverterTests
{
    [Fact]
    public void ClientAndCssConversion_AccountsForDprPageZoomOriginAndScrollOffset()
    {
        // DPR=1.5 (150% DPI), PageZoom=1.25 (125% 浏览器缩放) => EffectiveScale = 1.875
        // 视口相对客户区左上角偏移 (12, 80)（模拟工具栏/边框），视口尺寸 1500x900 物理像素
        var metrics = new ChromiumViewportMetrics(
            DevicePixelRatio: 1.5,
            PageZoom: 1.25,
            ViewportClientSize: new PixelSize(1500, 900),
            ViewportOriginInClient: new ClientPx(12, 80),
            VisualViewportOffsetCss: new CssPx(40.0, 100.0));

        Assert.Equal(1.875, metrics.EffectiveScale, 6);
        Assert.Equal(800.0, metrics.CssViewportWidth, 6);
        Assert.Equal(480.0, metrics.CssViewportHeight, 6);

        // CSS 点 (240.0, 300.0) => 相对偏移 (200.0, 200.0) * 1.875 = (375, 375) + (12, 80) = (387, 455)
        ClientPx client = ViewportCssCoordinateConverter.CssToClient(new CssPx(240.0, 300.0), metrics);
        Assert.Equal(new ClientPx(387, 455), client);

        CssPx roundTripCss = ViewportCssCoordinateConverter.ClientToCss(client, metrics);
        Assert.Equal(240.0, roundTripCss.X, 6);
        Assert.Equal(300.0, roundTripCss.Y, 6);
    }

    [Fact]
    public void FullMatrix_FrameClientCssRoundTripWithin1PhysicalPixelAcrossNegativeMultiMonitorAndScales()
    {
        double[] dprs = [1.0, 1.25, 1.5, 2.0];
        double[] zooms = [0.75, 1.0, 1.25, 1.5];
        double[] wgcScales = [1.0, 1.25, 1.5];
        (int Vx, int Vy)[] origins = [(0, 0), (-1920, -120)];

        foreach (var (vx, vy) in origins)
        {
            var extBounds = new ScreenRect(vx, vy, vx + 1600, vy + 1000);
            var clientOrigin = new ScreenPx(vx + 7, vy + 31);
            var frameGeometry = new FrameGeometry(
                FrameId: "f-chromium",
                WindowRef: new WindowRef("w-9"),
                GeometryVersion: 1,
                ExtFrameBounds: extBounds,
                ClientOrigin: clientOrigin,
                ContentSize: new PixelSize(1600, 1000),
                CropOrigin: new FramePx(0, 0),
                Scale: 1.0,
                MonitorDpi: 144,
                SystemDpi: 96,
                TargetAwareness: DpiAwarenessKind.PerMonitorV2);

            foreach (double wgcScale in wgcScales)
            {
                FrameGeometry scaledGeometry = frameGeometry with { Scale = wgcScale };
                foreach (double dpr in dprs)
                {
                    foreach (double zoom in zooms)
                    {
                        var viewport = new ChromiumViewportMetrics(
                            DevicePixelRatio: dpr,
                            PageZoom: zoom,
                            ViewportClientSize: new PixelSize(1200, 800),
                            ViewportOriginInClient: new ClientPx(10, 72),
                            VisualViewportOffsetCss: new CssPx(16.0, 24.0));

                        foreach ((int relX, int relY) in new[] { (0, 0), (120, 85), (600, 400), (1195, 795) })
                        {
                            var client = new ClientPx(viewport.ViewportOriginInClient.X + relX, viewport.ViewportOriginInClient.Y + relY);
                            FramePx frame = CoordinateConverter.ClientToFrame(client, scaledGeometry);

                            Assert.True(ViewportCssCoordinateConverter.TryFrameToCss(
                                frame, scaledGeometry, viewport, out CssPx css, out ErrorCode toCssErr));
                            Assert.Equal(ErrorCode.None, toCssErr);

                            Assert.True(ViewportCssCoordinateConverter.TryCssToFrame(
                                css, scaledGeometry, viewport, out FramePx backFrame, out ErrorCode toFrameErr));
                            Assert.Equal(ErrorCode.None, toFrameErr);

                            Assert.True(Math.Abs(backFrame.X - frame.X) <= 1,
                                $"Frame X 误差超过 1px: wgcScale={wgcScale}, dpr={dpr}, zoom={zoom}, in={frame}, out={backFrame}");
                            Assert.True(Math.Abs(backFrame.Y - frame.Y) <= 1,
                                $"Frame Y 误差超过 1px: wgcScale={wgcScale}, dpr={dpr}, zoom={zoom}, in={frame}, out={backFrame}");
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void BoundaryValidation_RejectsOutOfViewportCoordinatesAndInvalidMetrics()
    {
        var metrics = new ChromiumViewportMetrics(
            DevicePixelRatio: 2.0,
            PageZoom: 1.0,
            ViewportClientSize: new PixelSize(800, 600),
            ViewportOriginInClient: new ClientPx(10, 50));

        // 客户区有效范围 x:[10, 810), y:[50, 650)
        Assert.False(ViewportCssCoordinateConverter.TryClientToCss(new ClientPx(9, 50), metrics, out _, out ErrorCode errLeft));
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, errLeft);

        Assert.False(ViewportCssCoordinateConverter.TryClientToCss(new ClientPx(810, 100), metrics, out _, out ErrorCode errRight));
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, errRight);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ViewportCssCoordinateConverter.ClientToCss(new ClientPx(10, 650), metrics));

        // CSS 有效范围 x:[0, 400), y:[0, 300)
        Assert.False(ViewportCssCoordinateConverter.TryCssToClient(new CssPx(-0.1, 10), metrics, out _, out ErrorCode errCssNeg));
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, errCssNeg);

        Assert.False(ViewportCssCoordinateConverter.TryCssToClient(new CssPx(400.0, 10), metrics, out _, out ErrorCode errCssOver));
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, errCssOver);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ViewportCssCoordinateConverter.CssToClient(new CssPx(double.NaN, 10), metrics));

        // 非法 DPR / Zoom / 视口尺寸
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ViewportCssCoordinateConverter.ValidateMetrics(metrics with { DevicePixelRatio = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ViewportCssCoordinateConverter.ValidateMetrics(metrics with { PageZoom = -1.0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ViewportCssCoordinateConverter.ValidateMetrics(metrics with { ViewportClientSize = new PixelSize(0, 600) }));
    }

    [Fact]
    public void RectConversion_PreservesGeometryWithinViewport()
    {
        var metrics = new ChromiumViewportMetrics(
            DevicePixelRatio: 1.25,
            PageZoom: 1.0,
            ViewportClientSize: new PixelSize(1000, 500),
            ViewportOriginInClient: new ClientPx(0, 40));

        var cssRect = new CssRect(100.0, 40.0, 300.0, 120.0);
        ClientRect clientRect = ViewportCssCoordinateConverter.CssRectToClientRect(cssRect, metrics);
        Assert.Equal(new ClientRect(125, 90, 375, 190), clientRect);

        CssRect backCss = ViewportCssCoordinateConverter.ClientRectToCssRect(clientRect, metrics);
        Assert.Equal(cssRect.Left, backCss.Left, 6);
        Assert.Equal(cssRect.Top, backCss.Top, 6);
        Assert.Equal(cssRect.Right, backCss.Right, 6);
        Assert.Equal(cssRect.Bottom, backCss.Bottom, 6);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ViewportCssCoordinateConverter.ClientRectToCssRect(new ClientRect(0, 40, 1001, 200), metrics));
    }
}
