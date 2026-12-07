using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace AiDesktopSeat.Core;

public static unsafe class ScreenCapture
{
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    // DXGI & D3D11 native entry points
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        int[]? pFeatureLevels,
        uint featureLevelsCount,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IDXGIAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private const uint D3D11_SDK_VERSION = 7;
    private const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public int PointerPositionX;
        public int PointerPositionY;
        public int PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleCount;
        public uint SampleQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private static void SafeRelease(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            Marshal.Release(ptr);
            ptr = IntPtr.Zero;
        }
    }

    private static IntPtr GetVTableSlot(IntPtr obj, int slot)
    {
        IntPtr vtbl = *(IntPtr*)obj;
        return *((IntPtr*)vtbl + slot);
    }

    public static GpuReport ProbeGpu()
    {
        var report = new GpuReport();
        IntPtr factory = IntPtr.Zero;
        try
        {
            Guid iidFactory = IID_IDXGIFactory1;
            int hr = CreateDXGIFactory1(ref iidFactory, out factory);
            if (hr < 0)
            {
                report.DefaultD3D11Error = $"CreateDXGIFactory1 failed: 0x{hr:X8}";
                return report;
            }

            var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVTableSlot(factory, 12);
            for (uint i = 0; ; i++)
            {
                int ahr = enumAdapters1(factory, i, out IntPtr adapter);
                if (ahr == DXGI_ERROR_NOT_FOUND || ahr < 0) break;
                try
                {
                    var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, out DXGI_ADAPTER_DESC1, int>)GetVTableSlot(adapter, 10);
                    getDesc1(adapter, out var desc);

                    var enumOutputs = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVTableSlot(adapter, 7);
                    int outputs = 0;
                    for (uint o = 0; ; o++)
                    {
                        int ohr = enumOutputs(adapter, o, out IntPtr output);
                        if (ohr == DXGI_ERROR_NOT_FOUND || ohr < 0) break;
                        outputs++;
                        Marshal.Release(output);
                    }

                    report.Adapters.Add(new GpuAdapterInfo
                    {
                        Index = (int)i,
                        Description = desc.Description.Trim(),
                        VendorId = desc.VendorId,
                        DeviceId = desc.DeviceId,
                        DedicatedVideoMemoryMB = (ulong)desc.DedicatedVideoMemory / (1024 * 1024),
                        SharedSystemMemoryMB = (ulong)desc.SharedSystemMemory / (1024 * 1024),
                        IsSoftware = (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0,
                        Luid = $"{desc.LuidHighPart:X8}-{desc.LuidLowPart:X8}",
                        OutputCount = outputs
                    });
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }

            // Test default D3D11 hardware device creation
            int[] levels = [0xb100, 0xb000, 0xa100, 0xa000];
            int dhr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, 0,
                levels, (uint)levels.Length, D3D11_SDK_VERSION,
                out IntPtr device, out int featureLevel, out IntPtr ctx);
            if (dhr >= 0)
            {
                try
                {
                    report.DefaultD3D11FeatureLevel = $"0x{featureLevel:X4}";
                    Guid iidDxgiDev = IID_IDXGIDevice;
                    if (Marshal.QueryInterface(device, ref iidDxgiDev, out IntPtr dxgiDev) >= 0)
                    {
                        try
                        {
                            // IDXGIDevice::GetAdapter is slot 7
                            var getAdapter = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVTableSlot(dxgiDev, 7);
                            if (getAdapter(dxgiDev, out IntPtr devAdapter) >= 0)
                            {
                                try
                                {
                                    Guid iidA1 = IID_IDXGIAdapter1;
                                    if (Marshal.QueryInterface(devAdapter, ref iidA1, out IntPtr a1) >= 0)
                                    {
                                        try
                                        {
                                            var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, out DXGI_ADAPTER_DESC1, int>)GetVTableSlot(a1, 10);
                                            getDesc1(a1, out var desc);
                                            report.DefaultD3D11Adapter = desc.Description.Trim();
                                            report.DefaultD3D11IsHardware = (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0;
                                        }
                                        finally { Marshal.Release(a1); }
                                    }
                                }
                                finally { Marshal.Release(devAdapter); }
                            }
                        }
                        finally { Marshal.Release(dxgiDev); }
                    }
                }
                finally
                {
                    SafeRelease(ref ctx);
                    SafeRelease(ref device);
                }
            }
            else
            {
                report.DefaultD3D11Error = $"D3D11CreateDevice(HARDWARE) failed: 0x{dhr:X8}";
            }

            // Probe DXGI Desktop Duplication availability on any adapter with an output
            ProbeDxgiDuplication(factory, report);
        }
        catch (Exception ex)
        {
            report.DefaultD3D11Error ??= ex.Message;
        }
        finally
        {
            SafeRelease(ref factory);
        }
        return report;
    }

    private static void ProbeDxgiDuplication(IntPtr factory, GpuReport report)
    {
        var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVTableSlot(factory, 12);
        string? lastErr = "No DXGI output found";
        for (uint i = 0; ; i++)
        {
            int ahr = enumAdapters1(factory, i, out IntPtr adapter);
            if (ahr == DXGI_ERROR_NOT_FOUND || ahr < 0) break;
            try
            {
                var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, out DXGI_ADAPTER_DESC1, int>)GetVTableSlot(adapter, 10);
                getDesc1(adapter, out var desc);

                var enumOutputs = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVTableSlot(adapter, 7);
                int ohr = enumOutputs(adapter, 0, out IntPtr output);
                if (ohr < 0) continue;

                IntPtr output1 = IntPtr.Zero, device = IntPtr.Zero, ctx = IntPtr.Zero, dupl = IntPtr.Zero;
                try
                {
                    Guid iidO1 = IID_IDXGIOutput1;
                    int qhr = Marshal.QueryInterface(output, ref iidO1, out output1);
                    if (qhr < 0) { lastErr = $"QI IDXGIOutput1 failed: 0x{qhr:X8}"; continue; }

                    int[] levels = [0xb100, 0xb000, 0xa100, 0xa000];
                    int dhr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, IntPtr.Zero, 0,
                        levels, (uint)levels.Length, D3D11_SDK_VERSION, out device, out _, out ctx);
                    if (dhr < 0) { lastErr = $"D3D11CreateDevice({desc.Description.Trim()}) failed: 0x{dhr:X8}"; continue; }

                    var dupFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVTableSlot(output1, 22);
                    int duplHr = dupFn(output1, device, out dupl);
                    if (duplHr >= 0)
                    {
                        report.DxgiDuplicationSupported = true;
                        report.DxgiDuplicationOutputAdapter = desc.Description.Trim();
                        report.DxgiDuplicationError = null;
                        return;
                    }
                    lastErr = $"DuplicateOutput({desc.Description.Trim()}) failed: 0x{duplHr:X8}";
                }
                finally
                {
                    SafeRelease(ref dupl);
                    SafeRelease(ref ctx);
                    SafeRelease(ref device);
                    SafeRelease(ref output1);
                    Marshal.Release(output);
                }
            }
            finally
            {
                Marshal.Release(adapter);
            }
        }
        report.DxgiDuplicationSupported = false;
        report.DxgiDuplicationError = lastErr;
    }

    public static ScreenshotResult Capture(string engine = "auto", string format = "png", int jpegQuality = 85)
    {
        string req = (engine ?? "auto").Trim().ToLowerInvariant();
        if (req == "dxgi")
        {
            return CaptureDxgi(format, jpegQuality);
        }
        if (req == "gdi")
        {
            return CaptureGdi(format, jpegQuality, null);
        }

        // auto: prefer DXGI if it succeeds with a non-black frame, otherwise seamlessly fall back to GDI
        try
        {
            var dxgiRes = CaptureDxgi(format, jpegQuality);
            if (!dxgiRes.IsAllBlack) return dxgiRes;
            return CaptureGdi(format, jpegQuality, "DXGI returned all-black frame; fell back to GDI");
        }
        catch (Exception ex)
        {
            return CaptureGdi(format, jpegQuality, $"DXGI unavailable ({ex.Message}); used GDI");
        }
    }

    public static ScreenshotResult CaptureGdi(string format = "png", int jpegQuality = 85, string? fallbackNote = null)
    {
        var (left, top, width, height, dpi) = NativeInput.GetVirtualScreenMetrics();
        var swCap = Stopwatch.StartNew();

        IntPtr hdcSrc = GetDC(IntPtr.Zero);
        if (hdcSrc == IntPtr.Zero) throw new InvalidOperationException("GetDC(NULL) returned 0");
        IntPtr hdcDest = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;
        try
        {
            hdcDest = CreateCompatibleDC(hdcSrc);
            if (hdcDest == IntPtr.Zero) throw new InvalidOperationException("CreateCompatibleDC failed for the seat display.");
            hBitmap = CreateCompatibleBitmap(hdcSrc, width, height);
            if (hBitmap == IntPtr.Zero) throw new InvalidOperationException($"CreateCompatibleBitmap failed at {width}x{height}.");
            hOld = SelectObject(hdcDest, hBitmap);
            if (hOld == IntPtr.Zero || hOld == new IntPtr(-1)) throw new InvalidOperationException("SelectObject failed for the capture bitmap.");
            if (!BitBlt(hdcDest, 0, 0, width, height, hdcSrc, left, top, SRCCOPY | CAPTUREBLT))
            {
                int layeredError = Marshal.GetLastPInvokeError();
                if (!BitBlt(hdcDest, 0, 0, width, height, hdcSrc, left, top, SRCCOPY))
                    throw new InvalidOperationException($"BitBlt failed at {width}x{height} (layered={layeredError}, standard={Marshal.GetLastPInvokeError()}).");
                fallbackNote = "Used standard GDI capture because the display rejected layered capture.";
            }

            using var bmp = Image.FromHbitmap(hBitmap);
            swCap.Stop();

            bool allBlack = IsBitmapAllBlack(bmp);
            var swEnc = Stopwatch.StartNew();
            var (mime, b64) = EncodeBitmap(bmp, format, jpegQuality);
            swEnc.Stop();

            return new ScreenshotResult
            {
                Engine = "gdi",
                Width = width,
                Height = height,
                Dpi = dpi,
                CaptureMs = swCap.ElapsedMilliseconds,
                EncodeMs = swEnc.ElapsedMilliseconds,
                IsAllBlack = allBlack,
                MimeType = mime,
                ImageBase64 = b64,
                FallbackNote = fallbackNote
            };
        }
        finally
        {
            if (hdcDest != IntPtr.Zero && hOld != IntPtr.Zero && hOld != new IntPtr(-1)) SelectObject(hdcDest, hOld);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (hdcDest != IntPtr.Zero) DeleteDC(hdcDest);
            ReleaseDC(IntPtr.Zero, hdcSrc);
        }
    }

    public static ScreenshotResult CaptureDxgi(string format = "png", int jpegQuality = 85)
    {
        var (_, _, _, _, dpi) = NativeInput.GetVirtualScreenMetrics();
        var swCap = Stopwatch.StartNew();

        IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, output1 = IntPtr.Zero;
        IntPtr device = IntPtr.Zero, ctx = IntPtr.Zero, dupl = IntPtr.Zero;
        IntPtr desktopRes = IntPtr.Zero, desktopTex = IntPtr.Zero, stagingTex = IntPtr.Zero;

        try
        {
            Guid iidFactory = IID_IDXGIFactory1;
            int hr = CreateDXGIFactory1(ref iidFactory, out factory);
            if (hr < 0) throw new InvalidOperationException($"CreateDXGIFactory1 0x{hr:X8}");

            var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVTableSlot(factory, 12);
            for (uint i = 0; ; i++)
            {
                int ahr = enumAdapters1(factory, i, out IntPtr cand);
                if (ahr == DXGI_ERROR_NOT_FOUND || ahr < 0) break;
                var enumOutputs = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVTableSlot(cand, 7);
                if (enumOutputs(cand, 0, out output) >= 0)
                {
                    adapter = cand;
                    break;
                }
                Marshal.Release(cand);
            }
            if (adapter == IntPtr.Zero || output == IntPtr.Zero)
                throw new InvalidOperationException("No DXGI output found");

            Guid iidO1 = IID_IDXGIOutput1;
            hr = Marshal.QueryInterface(output, ref iidO1, out output1);
            if (hr < 0) throw new InvalidOperationException($"QI IDXGIOutput1 0x{hr:X8}");

            int[] levels = [0xb100, 0xb000, 0xa100, 0xa000];
            hr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, IntPtr.Zero, 0,
                levels, (uint)levels.Length, D3D11_SDK_VERSION, out device, out _, out ctx);
            if (hr < 0) throw new InvalidOperationException($"D3D11CreateDevice 0x{hr:X8}");

            var dupFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVTableSlot(output1, 22);
            hr = dupFn(output1, device, out dupl);
            if (hr < 0) throw new InvalidOperationException($"DuplicateOutput 0x{hr:X8}");

            var acquireNextFrame = (delegate* unmanaged[Stdcall]<IntPtr, uint, out DXGI_OUTDUPL_FRAME_INFO, out IntPtr, int>)GetVTableSlot(dupl, 8);
            var releaseFrame = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVTableSlot(dupl, 14);

            // First call right after DuplicateOutput sometimes returns an initial empty frame or timeout; try up to 3 times.
            bool acquired = false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                hr = acquireNextFrame(dupl, 350, out var info, out desktopRes);
                if (hr == DXGI_ERROR_WAIT_TIMEOUT) continue;
                if (hr < 0) throw new InvalidOperationException($"AcquireNextFrame 0x{hr:X8}");
                acquired = true;
                if (info.LastPresentTime != 0 || attempt == 2) break;
                SafeRelease(ref desktopRes);
                releaseFrame(dupl);
                acquired = false;
                Thread.Sleep(25);
            }
            if (!acquired || desktopRes == IntPtr.Zero)
                throw new InvalidOperationException("AcquireNextFrame timed out");

            try
            {
                Guid iidTex = IID_ID3D11Texture2D;
                hr = Marshal.QueryInterface(desktopRes, ref iidTex, out desktopTex);
                if (hr < 0) throw new InvalidOperationException($"QI ID3D11Texture2D 0x{hr:X8}");

                // ID3D11Texture2D::GetDesc is slot 10
                var getTexDesc = (delegate* unmanaged[Stdcall]<IntPtr, out D3D11_TEXTURE2D_DESC, void>)GetVTableSlot(desktopTex, 10);
                getTexDesc(desktopTex, out var desc);

                var stageDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = desc.Width,
                    Height = desc.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleCount = 1,
                    SampleQuality = 0,
                    Usage = 3, // D3D11_USAGE_STAGING
                    BindFlags = 0,
                    CPUAccessFlags = 0x20000, // D3D11_CPU_ACCESS_READ
                    MiscFlags = 0
                };

                // ID3D11Device::CreateTexture2D is slot 5
                var createTex2D = (delegate* unmanaged[Stdcall]<IntPtr, ref D3D11_TEXTURE2D_DESC, IntPtr, out IntPtr, int>)GetVTableSlot(device, 5);
                hr = createTex2D(device, ref stageDesc, IntPtr.Zero, out stagingTex);
                if (hr < 0) throw new InvalidOperationException($"CreateTexture2D staging 0x{hr:X8}");

                // ID3D11DeviceContext::CopyResource is slot 47
                var copyResource = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)GetVTableSlot(ctx, 47);
                copyResource(ctx, stagingTex, desktopTex);

                // ID3D11DeviceContext::Map is slot 14, Unmap is slot 15
                var mapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, out D3D11_MAPPED_SUBRESOURCE, int>)GetVTableSlot(ctx, 14);
                var unmapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)GetVTableSlot(ctx, 15);
                hr = mapFn(ctx, stagingTex, 0, 1 /* D3D11_MAP_READ */, 0, out var mapped);
                if (hr < 0) throw new InvalidOperationException($"Map 0x{hr:X8}");

                try
                {
                    int w = (int)desc.Width;
                    int h = (int)desc.Height;
                    using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    var bmpData = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int rowBytes = w * 4;
                        for (int y = 0; y < h; y++)
                        {
                            byte* srcRow = (byte*)mapped.pData + y * mapped.RowPitch;
                            byte* dstRow = (byte*)bmpData.Scan0 + y * bmpData.Stride;
                            Buffer.MemoryCopy(srcRow, dstRow, rowBytes, rowBytes);
                            // Ensure opaque alpha for PNG viewing
                            for (int x = 3; x < rowBytes; x += 4) dstRow[x] = 255;
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(bmpData);
                    }
                    swCap.Stop();

                    bool allBlack = IsBitmapAllBlack(bmp);
                    var swEnc = Stopwatch.StartNew();
                    var (mime, b64) = EncodeBitmap(bmp, format, jpegQuality);
                    swEnc.Stop();

                    return new ScreenshotResult
                    {
                        Engine = "dxgi",
                        Width = w,
                        Height = h,
                        Dpi = dpi,
                        CaptureMs = swCap.ElapsedMilliseconds,
                        EncodeMs = swEnc.ElapsedMilliseconds,
                        IsAllBlack = allBlack,
                        MimeType = mime,
                        ImageBase64 = b64
                    };
                }
                finally
                {
                    unmapFn(ctx, stagingTex, 0);
                }
            }
            finally
            {
                releaseFrame(dupl);
            }
        }
        finally
        {
            SafeRelease(ref stagingTex);
            SafeRelease(ref desktopTex);
            SafeRelease(ref desktopRes);
            SafeRelease(ref dupl);
            SafeRelease(ref ctx);
            SafeRelease(ref device);
            SafeRelease(ref output1);
            SafeRelease(ref output);
            SafeRelease(ref adapter);
            SafeRelease(ref factory);
        }
    }

    private static bool IsBitmapAllBlack(Bitmap bmp)
    {
        int stepX = Math.Max(1, bmp.Width / 24);
        int stepY = Math.Max(1, bmp.Height / 16);
        for (int y = 0; y < bmp.Height; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                var c = bmp.GetPixel(x, y);
                if (c.R != 0 || c.G != 0 || c.B != 0) return false;
            }
        }
        return true;
    }

    private static (string MimeType, string Base64) EncodeBitmap(Bitmap bmp, string format, int jpegQuality)
    {
        using var ms = new MemoryStream();
        if (string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase))
        {
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(jpegQuality, 20, 100));
            bmp.Save(ms, codec, encParams);
            return ("image/jpeg", Convert.ToBase64String(ms.ToArray()));
        }
        bmp.Save(ms, ImageFormat.Png);
        return ("image/png", Convert.ToBase64String(ms.ToArray()));
    }
}
