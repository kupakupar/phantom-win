using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Globalization;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Graphics.Gdi;
using WinRT;

namespace PhantomWin.Probe.Matrix;

internal sealed record WgcCaptureOutcome(
    bool Supported,
    bool Captured,
    int FrameWidth,
    int FrameHeight,
    double FirstFrameMs,
    bool HasNonUniformPixels,
    bool BorderPropertyPresent,
    bool? BorderAfterSetFalse,
    string? BorderSetError,
    bool DirtyRegionModePresent,
    string DriverKind,
    byte[]? BgraBytes,
    string? Error);

internal static unsafe class WgcAndOcrProbe
{
    [ComImport]
    [System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, in Guid iid, out nint result);
    }

    [ComImport]
    [System.Runtime.InteropServices.Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(in Guid iid, out nint pInterface);
    }

    [DllImport("d3d11.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    public static WgcCaptureOutcome TryCaptureWindow(long hwnd, int timeoutMs = 1500, bool tryBorderless = false)
    {
        bool supported = GraphicsCaptureSession.IsSupported();
        bool borderPresent = ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired");
        bool dirtyPresent = ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "DirtyRegionMode");
        if (!supported)
        {
            return new WgcCaptureOutcome(false, false, 0, 0, 0, false, borderPresent, null, null, dirtyPresent, "None", null, "GraphicsCaptureSession.IsSupported() == false");
        }

        ID3D11Device? d3dDevice = null;
        ID3D11DeviceContext? d3dContext = null;
        IDirect3DDevice? winrtDevice = null;
        GraphicsCaptureItem? item = null;
        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? session = null;
        string driverKind = "Hardware";

        try
        {
            D3D_FEATURE_LEVEL[] levels = [D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0];
            HRESULT hr = PInvoke.D3D11CreateDevice(
                null,
                D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                HMODULE.Null,
                D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                levels,
                7, // D3D11_SDK_VERSION
                out d3dDevice,
                out _,
                out d3dContext);

            if (hr.Failed || d3dDevice is null)
            {
                driverKind = "Warp";
                hr = PInvoke.D3D11CreateDevice(
                    null,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,
                    HMODULE.Null,
                    D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    levels,
                    7,
                    out d3dDevice,
                    out _,
                    out d3dContext);
                if (hr.Failed || d3dDevice is null)
                {
                    return new WgcCaptureOutcome(true, false, 0, 0, 0, false, borderPresent, null, null, dirtyPresent, driverKind, null, $"D3D11CreateDevice failed: 0x{hr.Value:X8}");
                }
            }

            nint dxgiPtr = Marshal.GetComInterfaceForObject<ID3D11Device, IDXGIDevice>(d3dDevice);
            try
            {
                int hrWinrt = CreateDirect3D11DeviceFromDXGIDevice(dxgiPtr, out nint graphicsDevicePtr);
                if (hrWinrt < 0 || graphicsDevicePtr == 0)
                {
                    return new WgcCaptureOutcome(true, false, 0, 0, 0, false, borderPresent, null, null, dirtyPresent, driverKind, null, $"CreateDirect3D11DeviceFromDXGIDevice failed: 0x{hrWinrt:X8}");
                }

                try
                {
                    winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevicePtr);
                }
                finally
                {
                    Marshal.Release(graphicsDevicePtr);
                }
            }
            finally
            {
                Marshal.Release(dxgiPtr);
            }

            var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            Guid itemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem
            int hrItem = factory.CreateForWindow((nint)hwnd, in itemGuid, out nint itemAbi);
            if (hrItem < 0 || itemAbi == 0)
            {
                return new WgcCaptureOutcome(true, false, 0, 0, 0, false, borderPresent, null, null, dirtyPresent, driverKind, null, $"CreateForWindow failed: 0x{hrItem:X8}");
            }

            try
            {
                item = MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemAbi);
            }
            finally
            {
                Marshal.Release(itemAbi);
            }

            if (item.Size.Width <= 0 || item.Size.Height <= 0)
            {
                return new WgcCaptureOutcome(true, false, item.Size.Width, item.Size.Height, 0, false, borderPresent, null, null, dirtyPresent, driverKind, null, $"GraphicsCaptureItem.Size={item.Size.Width}x{item.Size.Height}");
            }

            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                item.Size);

            session = framePool.CreateCaptureSession(item);
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
            {
                session.IsCursorCaptureEnabled = false;
            }

            bool? borderAfterSetFalse = null;
            string? borderSetError = null;
            if (tryBorderless && borderPresent)
            {
                try
                {
                    session.IsBorderRequired = false;
                    borderAfterSetFalse = session.IsBorderRequired;
                }
                catch (Exception bx)
                {
                    borderAfterSetFalse = null;
                    borderSetError = $"{bx.GetType().Name}: {bx.Message}";
                }
            }

            using var arrivedEvent = new ManualResetEventSlim(false);
            byte[]? capturedBytes = null;
            int frameW = 0;
            int frameH = 0;
            bool nonUniform = false;
            Exception? frameError = null;
            var sw = Stopwatch.StartNew();

            TypedEventHandler<Direct3D11CaptureFramePool, object> handler = (pool, _) =>
            {
                if (arrivedEvent.IsSet)
                {
                    using Direct3D11CaptureFrame? extra = pool.TryGetNextFrame();
                    return;
                }

                try
                {
                    using Direct3D11CaptureFrame? frame = pool.TryGetNextFrame();
                    if (frame is null)
                    {
                        return;
                    }

                    frameW = frame.ContentSize.Width;
                    frameH = frame.ContentSize.Height;
                    capturedBytes = CopySurfaceToBgra(d3dDevice, d3dContext!, frame.Surface, frameW, frameH, out nonUniform);
                    arrivedEvent.Set();
                }
                catch (Exception ex)
                {
                    frameError = ex;
                    arrivedEvent.Set();
                }
            };

            framePool.FrameArrived += handler;
            try
            {
                session.StartCapture();
                bool signaled = arrivedEvent.Wait(timeoutMs);
                sw.Stop();

                if (!signaled)
                {
                    return new WgcCaptureOutcome(true, false, item.Size.Width, item.Size.Height, sw.Elapsed.TotalMilliseconds, false, borderPresent, borderAfterSetFalse, borderSetError, dirtyPresent, driverKind, null, $"首帧超时 ({timeoutMs} ms)");
                }

                if (frameError is not null)
                {
                    return new WgcCaptureOutcome(true, false, frameW, frameH, sw.Elapsed.TotalMilliseconds, false, borderPresent, borderAfterSetFalse, borderSetError, dirtyPresent, driverKind, null, $"{frameError.GetType().Name}: {frameError.Message}");
                }

                return new WgcCaptureOutcome(true, true, frameW, frameH, sw.Elapsed.TotalMilliseconds, nonUniform, borderPresent, borderAfterSetFalse, borderSetError, dirtyPresent, driverKind, capturedBytes, null);
            }
            finally
            {
                framePool.FrameArrived -= handler;
            }
        }
        catch (Exception ex)
        {
            return new WgcCaptureOutcome(supported, false, 0, 0, 0, false, borderPresent, null, null, dirtyPresent, driverKind, null, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            session?.Dispose();
            framePool?.Dispose();
            item = null;
            winrtDevice?.Dispose();
            if (d3dContext is not null)
            {
                try { _ = Marshal.FinalReleaseComObject(d3dContext); } catch { }
            }

            if (d3dDevice is not null)
            {
                try { _ = Marshal.FinalReleaseComObject(d3dDevice); } catch { }
            }
        }
    }

    private static byte[] CopySurfaceToBgra(
        ID3D11Device device,
        ID3D11DeviceContext context,
        IDirect3DSurface surface,
        int width,
        int height,
        out bool hasNonUniformPixels)
    {
        hasNonUniformPixels = false;
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        Guid texGuid = typeof(ID3D11Texture2D).GUID;
        int hr = access.GetInterface(in texGuid, out nint srcPtr);
        if (hr < 0 || srcPtr == 0)
        {
            throw Marshal.GetExceptionForHR(hr) ?? new COMException("GetInterface(ID3D11Texture2D) failed", hr);
        }

        ID3D11Texture2D? srcTex = null;
        ID3D11Texture2D_unmanaged* pStaging = null;
        ID3D11Resource? stagingRes = null;

        try
        {
            srcTex = (ID3D11Texture2D)Marshal.GetObjectForIUnknown(srcPtr);
            D3D11_TEXTURE2D_DESC desc = default;
            srcTex.GetDesc(&desc);

            desc.Width = (uint)Math.Min(width, (int)desc.Width);
            desc.Height = (uint)Math.Min(height, (int)desc.Height);
            desc.MipLevels = 1;
            desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.SampleDesc.Count = 1;
            desc.SampleDesc.Quality = 0;
            desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            desc.MiscFlags = 0;

            device.CreateTexture2D(&desc, null, &pStaging);
            stagingRes = (ID3D11Resource)Marshal.GetObjectForIUnknown((nint)pStaging);
            context.CopyResource(stagingRes, (ID3D11Resource)srcTex);

            D3D11_MAPPED_SUBRESOURCE mapped = default;
            context.Map(stagingRes, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped);
            try
            {
                int w = (int)desc.Width;
                int h = (int)desc.Height;
                int rowBytes = w * 4;
                byte[] output = new byte[rowBytes * h];
                byte* srcBase = (byte*)mapped.pData;

                uint firstPixel = 0;
                bool hasFirst = false;

                for (int y = 0; y < h; y++)
                {
                    Span<byte> dstSpan = output.AsSpan(y * rowBytes, rowBytes);
                    ReadOnlySpan<byte> srcSpan = new(srcBase + ((long)y * mapped.RowPitch), rowBytes);
                    srcSpan.CopyTo(dstSpan);

                    if (!hasNonUniformPixels)
                    {
                        ReadOnlySpan<uint> rowPixels = MemoryMarshal.Cast<byte, uint>(dstSpan);
                        if (!hasFirst && rowPixels.Length > 0)
                        {
                            firstPixel = rowPixels[0];
                            hasFirst = true;
                        }

                        for (int x = 0; x < rowPixels.Length; x += 8)
                        {
                            if (rowPixels[x] != firstPixel)
                            {
                                hasNonUniformPixels = true;
                                break;
                            }
                        }
                    }
                }

                return output;
            }
            finally
            {
                context.Unmap(stagingRes, 0);
            }
        }
        finally
        {
            if (stagingRes is not null)
            {
                try { _ = Marshal.FinalReleaseComObject(stagingRes); } catch { }
            }

            if (pStaging is not null)
            {
                _ = Marshal.Release((nint)pStaging);
            }

            if (srcTex is not null)
            {
                try { _ = Marshal.FinalReleaseComObject(srcTex); } catch { }
            }

            Marshal.Release(srcPtr);
        }
    }

    public static int RunOcrCheck(string[] args)
    {
        string? outJson = null;
        string? bgraPath = null;
        int width = 0;
        int height = 0;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length:
                    outJson = args[++i];
                    break;
                case "--bgra-bin" when i + 1 < args.Length:
                    bgraPath = args[++i];
                    break;
                case "--width" when i + 1 < args.Length && int.TryParse(args[i + 1], out int w):
                    width = w;
                    i++;
                    break;
                case "--height" when i + 1 < args.Length && int.TryParse(args[i + 1], out int h):
                    height = h;
                    i++;
                    break;
            }
        }

        OcrCheckOutput result = ExecuteOcrCheck(bgraPath, width, height);
        string json = JsonSerializer.Serialize(result, ProbeLocalJsonContext.Default.OcrCheckOutput);
        if (!string.IsNullOrWhiteSpace(outJson))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outJson));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(outJson, json, new UTF8Encoding(false));
        }

        Console.WriteLine(json);
        return result.EngineCreated && result.ContainsExpectedChinese && result.ContainsExpectedAscii ? 0 : 1;
    }

    public static OcrCheckOutput ExecuteOcrCheck(string? bgraPath, int width, int height)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var lang = new Language("zh-Hans");
            bool supported = OcrEngine.IsLanguageSupported(lang);
            OcrEngine? engine = OcrEngine.TryCreateFromLanguage(lang);
            uint maxDim = OcrEngine.MaxImageDimension;

            if (engine is null)
            {
                sw.Stop();
                return new OcrCheckOutput(false, supported, maxDim, "none", 0, 0, string.Empty, false, false, sw.Elapsed.TotalMilliseconds, "OcrEngine.TryCreateFromLanguage(zh-Hans) 返回 null");
            }

            byte[] bgra;
            string source;
            if (!string.IsNullOrWhiteSpace(bgraPath) && File.Exists(bgraPath) && width > 0 && height > 0)
            {
                bgra = File.ReadAllBytes(bgraPath);
                source = "wgc";
            }
            else
            {
                width = 760;
                height = 240;
                bgra = RenderFallbackGdiDibBitmap(width, height);
                source = "gdi_dib_fallback";
            }

            IBuffer buffer = CryptographicBuffer.CreateFromByteArray(bgra);
            using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                buffer,
                BitmapPixelFormat.Bgra8,
                width,
                height,
                BitmapAlphaMode.Premultiplied);

            OcrResult ocrResult = engine.RecognizeAsync(bitmap).AsTask().GetAwaiter().GetResult();
            string rawText = ocrResult.Text ?? string.Empty;
            string compact = rawText.Replace(" ", string.Empty, StringComparison.Ordinal);

            bool hasChinese = compact.Contains("确定", StringComparison.Ordinal) &&
                              compact.Contains("后台测试", StringComparison.Ordinal);
            bool hasAscii = compact.Contains("PhantomWin", StringComparison.OrdinalIgnoreCase) &&
                            compact.Contains("26100", StringComparison.Ordinal);

            sw.Stop();
            return new OcrCheckOutput(true, supported, maxDim, source, width, height, rawText, hasChinese, hasAscii, sw.Elapsed.TotalMilliseconds, null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new OcrCheckOutput(false, false, 0, "error", 0, 0, string.Empty, false, false, sw.Elapsed.TotalMilliseconds, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static byte[] RenderFallbackGdiDibBitmap(int width, int height)
    {
        HDC screenDc = PInvoke.GetDC(HWND.Null);
        HDC memDc = PInvoke.CreateCompatibleDC(screenDc);
        DeleteObjectHBITMAPSafeHandle? hBitmap = null;
        DeleteObjectHFONTSafeHandle? hFont = null;

        try
        {
            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height; // top-down DIB
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0; // BI_RGB

            void* pBits = null;
            hBitmap = PInvoke.CreateDIBSection(memDc, &bmi, DIB_USAGE.DIB_RGB_COLORS, out pBits, null, 0);
            HGDIOBJ oldBmp = PInvoke.SelectObject(memDc, new HGDIOBJ(hBitmap.DangerousGetHandle()));

            HGDIOBJ whiteBrush = PInvoke.GetStockObject(GET_STOCK_OBJECT_FLAGS.WHITE_BRUSH);
            RECT full = new() { left = 0, top = 0, right = width, bottom = height };
            _ = PInvoke.FillRect(memDc, &full, new HBRUSH(whiteBrush.Value));

            LOGFONTW lf = new()
            {
                lfHeight = -28,
                lfWeight = 400,
                lfCharSet = FONT_CHARSET.DEFAULT_CHARSET,
                lfOutPrecision = FONT_OUTPUT_PRECISION.OUT_DEFAULT_PRECIS,
                lfClipPrecision = FONT_CLIP_PRECISION.CLIP_DEFAULT_PRECIS,
                lfQuality = FONT_QUALITY.CLEARTYPE_QUALITY,
                lfFaceName = "Microsoft YaHei UI"
            };
            hFont = PInvoke.CreateFontIndirect(in lf);
            HGDIOBJ oldFont = PInvoke.SelectObject(memDc, new HGDIOBJ(hFont.DangerousGetHandle()));
            _ = PInvoke.SetBkMode(memDc, BACKGROUND_MODE.TRANSPARENT);
            _ = PInvoke.SetTextColor(memDc, new COLORREF(0x00111111));

            string line1 = "确定  提交  后台测试  PhantomWin  26100";
            string line2 = "取消  设置  中文识别验证";
            RECT r1 = new() { left = 24, top = 40, right = width - 20, bottom = 100 };
            RECT r2 = new() { left = 24, top = 120, right = width - 20, bottom = 180 };

            fixed (char* p1 = line1)
            fixed (char* p2 = line2)
            {
                _ = PInvoke.DrawText(memDc, new PCWSTR(p1), line1.Length, ref r1, Windows.Win32.Graphics.Gdi.DRAW_TEXT_FORMAT.DT_LEFT | Windows.Win32.Graphics.Gdi.DRAW_TEXT_FORMAT.DT_SINGLELINE);
                _ = PInvoke.DrawText(memDc, new PCWSTR(p2), line2.Length, ref r2, Windows.Win32.Graphics.Gdi.DRAW_TEXT_FORMAT.DT_LEFT | Windows.Win32.Graphics.Gdi.DRAW_TEXT_FORMAT.DT_SINGLELINE);
            }

            _ = PInvoke.SelectObject(memDc, oldFont);
            _ = PInvoke.SelectObject(memDc, oldBmp);
            GC.KeepAlive(hFont);
            GC.KeepAlive(hBitmap);

            byte[] bytes = new byte[width * height * 4];
            Marshal.Copy((nint)pBits, bytes, 0, bytes.Length);
            // Set alpha = 255 for GDI-drawn pixels so WinRT SoftwareBitmap Premultiplied reads cleanly
            for (int i = 3; i < bytes.Length; i += 4)
            {
                bytes[i] = 255;
            }

            return bytes;
        }
        finally
        {
            hFont?.Dispose();
            hBitmap?.Dispose();
            _ = PInvoke.DeleteDC(memDc);
            _ = PInvoke.ReleaseDC(HWND.Null, screenDc);
        }
    }
}
