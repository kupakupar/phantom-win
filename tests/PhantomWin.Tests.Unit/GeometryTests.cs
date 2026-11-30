using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class GeometryTests
{
    private static readonly int[] DpiLevels = [96, 120, 144, 192];
    private static readonly DpiAwarenessKind[] AwarenessKinds =
    [
        DpiAwarenessKind.Unaware,
        DpiAwarenessKind.SystemAware,
        DpiAwarenessKind.PerMonitorV1,
        DpiAwarenessKind.PerMonitorV2
    ];

    private static readonly (int X, int Y)[] VirtualOrigins =
    [
        (0, 0),
        (-1920, -120),
        (-3840, -1080),
        (1920, -240)
    ];

    [Fact]
    public void ClientToTargetLogical_MatchesFinalPlanSection22Formulas()
    {
        var client = new ClientPx(150, 300);

        Assert.Equal(new TargetLogical(150, 300),
            CoordinateConverter.ClientToTargetLogical(client, monitorDpi: 144, systemDpi: 96, DpiAwarenessKind.PerMonitorV1));
        Assert.Equal(new TargetLogical(150, 300),
            CoordinateConverter.ClientToTargetLogical(client, monitorDpi: 192, systemDpi: 120, DpiAwarenessKind.PerMonitorV2));
        Assert.Equal(new TargetLogical(100, 200),
            CoordinateConverter.ClientToTargetLogical(client, monitorDpi: 144, systemDpi: 96, DpiAwarenessKind.SystemAware));
        Assert.Equal(new TargetLogical(125, 250),
            CoordinateConverter.ClientToTargetLogical(client, monitorDpi: 144, systemDpi: 120, DpiAwarenessKind.SystemAware));
        Assert.Equal(new TargetLogical(100, 200),
            CoordinateConverter.ClientToTargetLogical(client, monitorDpi: 144, systemDpi: 120, DpiAwarenessKind.Unaware));
        Assert.Equal(new TargetLogical(75, 150),
            CoordinateConverter.ClientToTargetLogical(client, monitorDpi: 192, systemDpi: 144, DpiAwarenessKind.Unaware));
    }

    [Fact]
    public void ClientToTargetLogical_UsesMidpointRoundingAwayFromZeroForPositiveAndNegativeCoords()
    {
        // 1 * 96 / 192 = 0.5 -> 1; -1 * 96 / 192 = -0.5 -> -1
        TargetLogical result = CoordinateConverter.ClientToTargetLogical(
            new ClientPx(1, -1),
            monitorDpi: 192,
            systemDpi: 96,
            DpiAwarenessKind.Unaware);

        Assert.Equal(new TargetLogical(1, -1), result);

        // 3 * 96 / 192 = 1.5 -> 2; -3 * 96 / 192 = -1.5 -> -2
        TargetLogical negativeMid = CoordinateConverter.ClientToTargetLogical(
            new ClientPx(3, -3),
            monitorDpi: 192,
            systemDpi: 96,
            DpiAwarenessKind.SystemAware);

        Assert.Equal(new TargetLogical(2, -2), negativeMid);
    }

    [Fact]
    public void FullMatrix_DpiAwareness_DpiLevels_NegativeCoords_ExtendedFrameOffset_CropAndScale_RoundTripWithin1Px()
    {
        double[] scales = [0.5, 1.0, 1.25, 1.5, 2.0];
        FramePx[] cropOrigins = [new(0, 0), new(64, 32)];
        int[] extFrameOffsetsX = [0, 7];
        int[] sampleOffsets = [-1920, -120, -7, -1, 0, 1, 7, 15, 127, 400, 812, 1920];

        foreach (DpiAwarenessKind awareness in AwarenessKinds)
        {
            foreach (int monitorDpi in DpiLevels)
            {
                foreach (int systemDpi in DpiLevels)
                {
                    foreach (var (vx, vy) in VirtualOrigins)
                    {
                        foreach (int frameOffsetX in extFrameOffsetsX)
                        {
                            var extBounds = new ScreenRect(vx, vy, vx + 1280, vy + 800);
                            var clientOrigin = new ScreenPx(vx + frameOffsetX, vy + 30);

                            foreach (FramePx cropOrigin in cropOrigins)
                            {
                                foreach (double scale in scales)
                                {
                                    var geometry = new FrameGeometry(
                                        FrameId: "f1",
                                        WindowRef: new WindowRef("w1-1"),
                                        GeometryVersion: 1,
                                        ExtFrameBounds: extBounds,
                                        ClientOrigin: clientOrigin,
                                        ContentSize: new PixelSize(1280, 800),
                                        CropOrigin: cropOrigin,
                                        Scale: scale,
                                        MonitorDpi: monitorDpi,
                                        SystemDpi: systemDpi,
                                        TargetAwareness: awareness);

                                    foreach (int dx in sampleOffsets)
                                    {
                                        int dy = dx / 2;
                                        var screen = new ScreenPx(clientOrigin.X + dx, clientOrigin.Y + dy);

                                        // Screen <-> Client 必须完全精确（0 误差）
                                        ClientPx client = CoordinateConverter.ScreenToClient(screen, geometry);
                                        ScreenPx backFromClient = CoordinateConverter.ClientToScreen(client, geometry);
                                        Assert.Equal(screen, backFromClient);

                                        // Client <-> TargetLogical 往返物理像素误差 <= 1
                                        TargetLogical logical = CoordinateConverter.ClientToTargetLogical(client, geometry);
                                        ClientPx backFromLogical = CoordinateConverter.TargetLogicalToClient(logical, geometry);
                                        Assert.True(Math.Abs(backFromLogical.X - client.X) <= 1,
                                            $"Awareness={awareness}, monDpi={monitorDpi}, sysDpi={systemDpi}, client={client}, back={backFromLogical}");
                                        Assert.True(Math.Abs(backFromLogical.Y - client.Y) <= 1,
                                            $"Awareness={awareness}, monDpi={monitorDpi}, sysDpi={systemDpi}, client={client}, back={backFromLogical}");

                                        // Screen <-> Frame 往返物理像素误差 <= 1
                                        FramePx frame = CoordinateConverter.ScreenToFrame(screen, geometry);
                                        ScreenPx backFromFrame = CoordinateConverter.FrameToScreen(frame, geometry);
                                        Assert.True(Math.Abs(backFromFrame.X - screen.X) <= 1,
                                            $"Scale={scale}, crop={cropOrigin}, screen={screen}, back={backFromFrame}");
                                        Assert.True(Math.Abs(backFromFrame.Y - screen.Y) <= 1,
                                            $"Scale={scale}, crop={cropOrigin}, screen={screen}, back={backFromFrame}");

                                        // Frame <-> Client 往返物理像素误差 <= 1
                                        ClientPx clientFromFrame = CoordinateConverter.FrameToClient(frame, geometry);
                                        FramePx frameFromClient = CoordinateConverter.ClientToFrame(clientFromFrame, geometry);
                                        ScreenPx screenRoundTrip = CoordinateConverter.FrameToScreen(frameFromClient, geometry);
                                        Assert.True(Math.Abs(screenRoundTrip.X - screen.X) <= 1);
                                        Assert.True(Math.Abs(screenRoundTrip.Y - screen.Y) <= 1);

                                        // 完整链路 Screen -> Frame -> Client -> TargetLogical -> Client -> Frame -> Screen
                                        if (scale >= 1.0)
                                        {
                                            TargetLogical chainLogical = CoordinateConverter.ClientToTargetLogical(clientFromFrame, geometry);
                                            ClientPx chainClient = CoordinateConverter.TargetLogicalToClient(chainLogical, geometry);
                                            FramePx chainFrame = CoordinateConverter.ClientToFrame(chainClient, geometry);
                                            ScreenPx chainScreen = CoordinateConverter.FrameToScreen(chainFrame, geometry);

                                            Assert.True(Math.Abs(chainScreen.X - screen.X) <= 1,
                                                $"FullChain X diff > 1: {awareness}, mon={monitorDpi}, sys={systemDpi}, scale={scale}, in={screen}, out={chainScreen}");
                                            Assert.True(Math.Abs(chainScreen.Y - screen.Y) <= 1,
                                                $"FullChain Y diff > 1: {awareness}, mon={monitorDpi}, sys={systemDpi}, scale={scale}, in={screen}, out={chainScreen}");
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void ScreenRectToClient_And_ComputeExtendedFrameClientOffset_WorkWithNegativeVirtualCoordsAnd7PxBorder()
    {
        var extBounds = new ScreenRect(-1920, -120, -1120, 480);
        var clientOrigin = new ScreenPx(-1913, -90);

        FramePx offset = CoordinateConverter.ComputeExtendedFrameClientOffset(extBounds, clientOrigin);
        Assert.Equal(new FramePx(7, 30), offset);

        var buttonInScreen = new ScreenRect(-1800, -40, -1720, -12);
        ClientRect clientRect = CoordinateConverter.ScreenRectToClient(buttonInScreen, clientOrigin);

        Assert.Equal(new ClientRect(113, 50, 193, 78), clientRect);
        Assert.Equal(80, clientRect.Width);
        Assert.Equal(28, clientRect.Height);
        Assert.False(clientRect.IsEmpty);
        Assert.Equal(new ClientPx(153, 64), clientRect.Center);
        Assert.Equal(buttonInScreen, CoordinateConverter.ClientRectToScreen(clientRect, clientOrigin));
    }

    [Fact]
    public void InvalidDpiOrScale_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CoordinateConverter.ClientToTargetLogical(new ClientPx(10, 10), 0, 96, DpiAwarenessKind.Unaware));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CoordinateConverter.ClientToTargetLogical(new ClientPx(10, 10), 96, 0, DpiAwarenessKind.SystemAware));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CoordinateConverter.TargetLogicalToClient(new TargetLogical(10, 10), -96, 96, DpiAwarenessKind.Unaware));

        var badGeometry = new FrameGeometry(
            "f0",
            new WindowRef("w1"),
            1,
            new ScreenRect(0, 0, 100, 100),
            new ScreenPx(0, 0),
            new PixelSize(100, 100),
            new FramePx(0, 0),
            Scale: 0.0,
            MonitorDpi: 96,
            SystemDpi: 96,
            DpiAwarenessKind.PerMonitorV2);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CoordinateConverter.FrameToScreen(new FramePx(10, 10), badGeometry));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CoordinateConverter.ScreenToFrame(new ScreenPx(10, 10), badGeometry with { Scale = double.NaN }));
    }
}
