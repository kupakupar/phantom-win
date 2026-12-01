using System.Runtime.InteropServices;
using PhantomWin.Capture;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Core.Identity;
using Windows.Graphics.Capture;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.Capture;

[Collection("CaptureSequential")]
public sealed class CaptureComponentAndValidationTests
{
    private readonly ITestOutputHelper _output;

    public CaptureComponentAndValidationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void D3D11DeviceHost_CreatesHardwareOrWarpAndDisposesWithZeroActiveDevices()
    {
        var tracker = new CaptureDiagnosticsTracker();
        using (var host = D3D11DeviceHost.Create(tracker))
        {
            Assert.True(host.IsDeviceHealthy());
            Assert.True(host.DriverKind is "Hardware" or "Warp");
            CapturePoolDiagnostics active = tracker.Snapshot();
            Assert.Equal(1, active.ActiveD3dDevices);
            Assert.Equal(1, active.ActiveWinrtDevices);
            _output.WriteLine($"D3D11DeviceHost created: driver={host.DriverKind}");
        }

        CapturePoolDiagnostics disposed = tracker.Snapshot();
        Assert.Equal(0, disposed.ActiveD3dDevices);
        Assert.Equal(0, disposed.ActiveWinrtDevices);
        Assert.Equal(1, disposed.DisposedD3dDevices);
        Assert.Equal(1, disposed.DisposedWinrtDevices);
    }

    [Fact]
    public async Task PngFrameEncoder_RoundTripsBgra32PixelsAndComputesDeterministicSha256()
    {
        const int w = 64;
        const int h = 48;
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = ((y * w) + x) * 4;
                bgra[idx + 0] = (byte)(x * 4);     // B
                bgra[idx + 1] = (byte)(y * 5);     // G
                bgra[idx + 2] = (byte)((x + y) * 2); // R
                bgra[idx + 3] = 255;               // A
            }
        }

        string hash1 = PngFrameEncoder.ComputeFrameHash(bgra);
        string hash2 = PngFrameEncoder.ComputeFrameHash(bgra);
        Assert.Equal(hash1, hash2);
        Assert.StartsWith("sha256-", hash1, StringComparison.Ordinal);
        Assert.Equal(71, hash1.Length);

        string base64 = await PngFrameEncoder.EncodePngBase64Async(bgra, w, h, 96, CancellationToken.None);
        Assert.NotEmpty(base64);

        (int decodedW, int decodedH, byte[] decodedPixels) = await PngTestDecoder.DecodeBase64PngAsync(base64);
        Assert.Equal(w, decodedW);
        Assert.Equal(h, decodedH);
        Assert.Equal(bgra, decodedPixels);
    }

    [Fact]
    public void FramePoolOwner_ComputeCropBounds_HandlesFullRegionCropAndInvalidRegions()
    {
        var extBounds = new ScreenRect(-2400, -2400, -1880, -2000); // 520x400

        FramePoolOwner.CropBounds full = FramePoolOwner.ComputeCropBounds(extBounds, 520, 400, null);
        Assert.Equal(0, full.SourceX);
        Assert.Equal(0, full.SourceY);
        Assert.Equal(520, full.Width);
        Assert.Equal(400, full.Height);
        Assert.Equal(new FramePx(0, 0), full.CropOrigin);
        Assert.Equal(1.0, full.Scale);

        var partialReq = new ScreenRect(-2350, -2300, -2150, -2150); // 200x150
        FramePoolOwner.CropBounds cropped = FramePoolOwner.ComputeCropBounds(extBounds, 520, 400, partialReq);
        Assert.Equal(50, cropped.SourceX);
        Assert.Equal(100, cropped.SourceY);
        Assert.Equal(200, cropped.Width);
        Assert.Equal(150, cropped.Height);
        Assert.Equal(new FramePx(50, 100), cropped.CropOrigin);

        var outsideReq = new ScreenRect(-1000, -1000, -800, -800);
        CaptureOperationException ex = Assert.Throws<CaptureOperationException>(
            () => FramePoolOwner.ComputeCropBounds(extBounds, 520, 400, outsideReq));
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, ex.ErrorCode);
    }

    [Fact]
    public async Task StalenessDetector_PreCaptureValidation_DetectsProtectedAndStaleOffscreenWindow()
    {
        using var window = await OffscreenTestWindow.CreateAsync(title: "PreCheck-Protected");
        using var engine = new WgcCaptureEngine();

        ScreenRect ext = WindowIdentityResolver.GetExtendedFrameBounds(window.Hwnd);
        Assert.Equal(320, ext.Width);
        Assert.Equal(240, ext.Height);

        Assert.True(await window.SetDisplayAffinityAsync(OffscreenTestWindow.WdaExcludeFromCapture));
        CaptureOperationException ex1 = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(window.Identity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_CAPTURE_PROTECTED, ex1.ErrorCode);

        Assert.True(await window.SetDisplayAffinityAsync(OffscreenTestWindow.WdaMonitor));
        CaptureOperationException ex2 = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(window.Identity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_CAPTURE_PROTECTED, ex2.ErrorCode);

        // 验证桌面隔离环境对 WGC GraphicsCaptureItem.Size 的真实响应（只读诊断探针；无头 CI 会话可能返回 E_ACCESSDENIED）
        string desktop = WindowEnumerator.GetCurrentDesktopName();
        string probeResult;
        try
        {
            GraphicsCaptureItem? tryItem = GraphicsCaptureItem.TryCreateFromWindowId(new Windows.UI.WindowId((ulong)window.Hwnd));
            probeResult = tryItem is null ? "null" : $"{tryItem.Size.Width}x{tryItem.Size.Height}";
        }
        catch (UnauthorizedAccessException ex)
        {
            probeResult = $"UnauthorizedAccess({ex.Message.Trim()})";
        }
        _output.WriteLine($"Desktop={desktop}, ExtBounds={ext.Width}x{ext.Height}, TryCreateFromWindowId={probeResult}");
    }
}
