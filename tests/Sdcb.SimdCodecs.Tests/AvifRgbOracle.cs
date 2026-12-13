using System.Runtime.InteropServices;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// <b>libavif</b>'s YUV → RGB conversion (<c>avifImageYUVToRGB</c>) as an external oracle for the AVIF decoder's
/// colour stage: Y / Cb / Cr planes in, RGBA out, with bilinear chroma upsampling and libavif's own (not libyuv's)
/// arithmetic. Loaded from the file named by <c>SIMDCODECS_LIBAVIF</c>, else <c>avif.dll</c> from vcpkg
/// (<c>VCPKG_ROOT</c>) on Windows or the system's <c>libavif.so.16</c> on Linux (Ubuntu's <c>libavif16</c>).
/// <para>
/// <b>Clean-room.</b> A black box through its public API: the function signatures, enumerator values and the leading
/// fields of <c>avifImage</c> / <c>avifRGBImage</c> come from libavif's public header (no behaviour is taken from it),
/// and <see cref="Resolve"/> checks the field offsets against what the library does before any test relies on them.
/// </para>
/// </summary>
internal static unsafe class AvifRgbOracle
{
    public const string LibraryVariable = "SIMDCODECS_LIBAVIF";

    private const string HowToGet =
        "Linux: `apt-get install libavif16`; Windows: `vcpkg install \"libavif[dav1d]:x64-windows\"` with VCPKG_ROOT set; or set " +
        LibraryVariable + " to the library file.";

    // avifPixelFormat; avifPlanesFlag AVIF_PLANES_YUV; avifRGBFormat RGBA; avifChromaUpsampling BILINEAR;
    // avifResult OK / NOT_IMPLEMENTED.
    private const int Yuv444 = 1, Yuv422 = 2, Yuv420 = 3, Yuv400 = 4, PlanesYuv = 1, RgbaFormat = 1, Bilinear = 4;
    public const int ResultOk = 0, ResultNotImplemented = 4;

    // Offsets of the avifImage fields written (header layout, checked by Resolve): yuvRange, yuvChromaSamplePosition,
    // colorPrimaries, matrixCoefficients.
    private const int ImgYuvRange = 16, ImgChromaSamplePosition = 20, ImgColorPrimaries = 104, ImgMatrixCoefficients = 108;

    [StructLayout(LayoutKind.Sequential)]
    private struct RgbImage
    {
        public uint Width, Height, Depth;
        public int Format, ChromaUpsampling, ChromaDownsampling, AvoidLibYuv, IgnoreAlpha, AlphaPremultiplied, IsFloat, MaxThreads;
        public byte* Pixels;
        public uint RowBytes;
    }

    private sealed class Api
    {
        public required string Version;
        public delegate* unmanaged<uint, uint, uint, int, byte*> ImageCreate;
        public delegate* unmanaged<byte*, void> ImageDestroy;
        public delegate* unmanaged<byte*, uint, int> AllocatePlanes;
        public delegate* unmanaged<byte*, int, byte*> Plane;
        public delegate* unmanaged<byte*, int, uint> PlaneRowBytes;
        public delegate* unmanaged<RgbImage*, byte*, void> RgbSetDefaults;
        public delegate* unmanaged<byte*, RgbImage*, int> YuvToRgb;
    }

    private static readonly Lazy<(Api? Api, string Reason)> Resolved = new(Resolve);

    public static bool IsAvailable => Resolved.Value.Api is not null;

    public static string Version => Resolved.Value.Api?.Version ?? "(unavailable)";

    /// <summary>Skips when libavif is missing, or fails when <c>REQUIRE_ORACLES=1</c> says it should be there.</summary>
    public static void RequireOrSkip() => OracleGate.RequireOrSkip(IsAvailable, "libavif", Resolved.Value.Reason);

    /// <summary>The colour parameters of one conversion.</summary>
    public readonly record struct Setup(int BitDepth, int SubX, int SubY, bool Monochrome, int MatrixCoefficients,
        int ColourPrimaries, bool FullRange, int ChromaSamplePosition = 0);

    /// <summary>
    /// Converts tight planes (<paramref name="cb"/> / <paramref name="cr"/> of the subsampled size) to RGBA of
    /// <paramref name="outDepth"/> bits (8: bytes; 16: native-endian ushorts as bytes). Returns libavif's result code
    /// with null pixels when it is not <see cref="ResultOk"/>.
    /// </summary>
    public static (int Result, byte[]? Rgba) Convert(int width, int height, in Setup s, ushort[] y, ushort[]? cb, ushort[]? cr, int outDepth) =>
        Convert(Resolved.Value.Api ?? throw new InvalidOperationException("libavif oracle is not available."), width, height, s, y, cb, cr, outDepth);

    private static (int Result, byte[]? Rgba) Convert(Api api, int width, int height, in Setup s, ushort[] y, ushort[]? cb, ushort[]? cr, int outDepth)
    {
        int format = s.Monochrome ? Yuv400 : (s.SubX, s.SubY) switch { (0, 0) => Yuv444, (1, 0) => Yuv422, (1, 1) => Yuv420, _ => throw new ArgumentException("subsampling") };
        byte* img = api.ImageCreate((uint)width, (uint)height, (uint)s.BitDepth, format);
        if (img == null) throw new InvalidOperationException("avifImageCreate failed.");
        try
        {
            *(int*)(img + ImgYuvRange) = s.FullRange ? 1 : 0;
            *(int*)(img + ImgChromaSamplePosition) = s.ChromaSamplePosition;
            *(ushort*)(img + ImgColorPrimaries) = (ushort)s.ColourPrimaries;
            *(ushort*)(img + ImgMatrixCoefficients) = (ushort)s.MatrixCoefficients;
            int rc = api.AllocatePlanes(img, PlanesYuv);
            if (rc != ResultOk) throw new InvalidOperationException($"avifImageAllocatePlanes failed: {rc}");
            int cw = (width + s.SubX) >> s.SubX, ch = (height + s.SubY) >> s.SubY;
            Fill(api, img, 0, y, width, height, s.BitDepth);
            if (!s.Monochrome)
            {
                Fill(api, img, 1, cb!, cw, ch, s.BitDepth);
                Fill(api, img, 2, cr!, cw, ch, s.BitDepth);
            }

            RgbImage rgb;
            api.RgbSetDefaults(&rgb, img);
            rgb.Format = RgbaFormat;
            rgb.Depth = (uint)outDepth;
            rgb.ChromaUpsampling = Bilinear;
            rgb.AvoidLibYuv = 1;
            int bpp = outDepth > 8 ? 8 : 4;
            var pixels = new byte[width * height * bpp];
            fixed (byte* p = pixels)
            {
                rgb.Pixels = p;
                rgb.RowBytes = (uint)(width * bpp);
                rc = api.YuvToRgb(img, &rgb);
            }
            return rc == ResultOk ? (rc, pixels) : (rc, null);
        }
        finally
        {
            api.ImageDestroy(img);
        }
    }

    private static void Fill(Api api, byte* img, int channel, ushort[] src, int w, int h, int depth)
    {
        byte* p = api.Plane(img, channel);
        uint rb = api.PlaneRowBytes(img, channel);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (depth > 8) ((ushort*)(p + y * rb))[x] = src[y * w + x];
                else p[y * rb + x] = (byte)src[y * w + x];
            }
        }
    }

    private static (Api?, string) Resolve()
    {
        string? path = Environment.GetEnvironmentVariable(LibraryVariable) is { Length: > 0 } env ? env : null;
        nint lib = 0;
        if (path is not null)
        {
            if (!NativeLibrary.TryLoad(path, out lib)) return (null, $"{path} ({LibraryVariable}) did not load. {HowToGet}");
        }
        else if (OperatingSystem.IsWindows())
        {
            if (Environment.GetEnvironmentVariable("VCPKG_ROOT") is { Length: > 0 } root)
            {
                path = Path.Combine(root, "installed", "x64-windows", "bin", "avif.dll");
                if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out lib)) lib = 0;
            }
        }
        else if (!NativeLibrary.TryLoad("libavif.so.16", out lib))
        {
            lib = 0;
        }
        if (lib == 0) return (null, $"libavif not found. {HowToGet}");

        var api = new Api
        {
            Version = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint>)NativeLibrary.GetExport(lib, "avifVersion"))()) ?? "?",
            ImageCreate = (delegate* unmanaged<uint, uint, uint, int, byte*>)NativeLibrary.GetExport(lib, "avifImageCreate"),
            ImageDestroy = (delegate* unmanaged<byte*, void>)NativeLibrary.GetExport(lib, "avifImageDestroy"),
            AllocatePlanes = (delegate* unmanaged<byte*, uint, int>)NativeLibrary.GetExport(lib, "avifImageAllocatePlanes"),
            Plane = (delegate* unmanaged<byte*, int, byte*>)NativeLibrary.GetExport(lib, "avifImagePlane"),
            PlaneRowBytes = (delegate* unmanaged<byte*, int, uint>)NativeLibrary.GetExport(lib, "avifImagePlaneRowBytes"),
            RgbSetDefaults = (delegate* unmanaged<RgbImage*, byte*, void>)NativeLibrary.GetExport(lib, "avifRGBImageSetDefaults"),
            YuvToRgb = (delegate* unmanaged<byte*, RgbImage*, int>)NativeLibrary.GetExport(lib, "avifImageYUVToRGB"),
        };
        SelfCheck(api);
        return (api, "");
    }

    /// <summary>
    /// The field offsets in use, checked against the library: a created image reads back its size, depth and format
    /// at the header's offsets; <c>avifRGBImageSetDefaults</c> fills every <see cref="RgbImage"/> field as its
    /// documentation says (so the pixel pointer is where this layout puts it); and the written range and matrix
    /// reach the conversion (BT.709 and BT.601 give different red for one strong Cr sample, limited and full range
    /// different black). A failure here throws: a wrong layout must not pass as a skip.
    /// </summary>
    private static void SelfCheck(Api api)
    {
        byte* img = api.ImageCreate(5, 3, 8, Yuv444);
        try
        {
            uint* u = (uint*)img;
            if (u[0] != 5 || u[1] != 3 || u[2] != 8 || u[3] != Yuv444)
                throw new InvalidOperationException($"libavif {api.Version}: avifImage layout differs from the one this oracle assumes.");
            RgbImage rgb;
            new Span<byte>(&rgb, sizeof(RgbImage)).Fill(0xCC);
            api.RgbSetDefaults(&rgb, img);
            if (rgb.Width != 5 || rgb.Height != 3 || rgb.Depth != 8 || rgb.Format != RgbaFormat || rgb.Pixels != null || rgb.RowBytes != 0 ||
                rgb.IsFloat != 0 || rgb.MaxThreads != 1)
                throw new InvalidOperationException($"libavif {api.Version}: avifRGBImage layout differs from the one this oracle assumes.");
        }
        finally
        {
            api.ImageDestroy(img);
        }

        // Black (Y 16, neutral chroma) is 0 in limited range and 16 in full range; Cr 240 adds more red in BT.601
        // (1.402) than BT.709 (1.5748) only once range scaling applies, so compare the matrices at full range.
        byte Red(int mc, bool full, ushort yv, ushort crv)
        {
            var s = new Setup(8, 0, 0, false, mc, 1, full);
            ushort[] y = [yv], cb = [128], cr = [crv];
            var (rc, px) = Convert(api, 1, 1, s, y, cb, cr, 8);
            return rc == ResultOk ? px![0] : throw new InvalidOperationException($"libavif {api.Version}: self-check conversion failed ({rc}).");
        }
        if (Red(1, false, 16, 128) != 0 || Red(1, true, 16, 128) != 16 || Red(1, true, 64, 200) == Red(6, true, 64, 200))
            throw new InvalidOperationException($"libavif {api.Version}: range / matrix fields are not where this oracle writes them.");
    }
}
