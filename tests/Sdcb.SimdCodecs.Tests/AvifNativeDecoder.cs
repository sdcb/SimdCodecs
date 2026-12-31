using System.Runtime.InteropServices;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// <b>libavif</b> with its AV1 decoder (dav1d or libaom) as an external decoder for the files our encoder writes: strict
/// parsing, and the Y / Cb / Cr / alpha planes of every frame. The library is found as <see cref="AvifRgbOracle"/> finds
/// it. Clean-room: a black box through its public API; the struct offsets come from the public header and are checked
/// by <see cref="SelfCheck"/> on a file of known content.
/// </summary>
internal static unsafe class AvifNativeDecoder
{
    internal sealed record Frame(ushort[][] Planes, ushort[]? Alpha, double DurationSeconds);

    internal sealed record Result(int Width, int Height, int Depth, int YuvFormat, bool FullRange, bool Premultiplied, byte[] Icc,
        int Primaries, int Transfer, int Matrix, int MaxCll, int MaxPall, int Irot, int Imir, byte[] Exif, byte[] Xmp, int RepetitionCount,
        IReadOnlyList<Frame> Frames);

    // avifDecoder: the image after eleven 32-bit fields; then index, count, progressive state, the image timing
    // (timescale, pts, ptsInTimescales, duration, durationInTimescales) and the sequence's own timing.
    private const int DecImage = 48, DecImageCount = 60, DecTimingDuration = 96, DecRepetitionCount = 136;
    // avifImage, as in AvifRgbOracle.
    private const int ImgWidth = 0, ImgHeight = 4, ImgDepth = 8, ImgFormat = 12, ImgRange = 16, ImgAlphaPremultiplied = 80, ImgIcc = 88,
        ImgPrimaries = 104, ImgTransfer = 106, ImgMatrix = 108, ImgClli = 110, ImgTransformFlags = 116, ImgIrot = 160, ImgImir = 161, ImgExif = 168, ImgXmp = 184;

    private static readonly Lazy<nint> Library = new(() =>
        Environment.GetEnvironmentVariable(AvifRgbOracle.LibraryVariable) is { Length: > 0 } path ? NativeLibrary.Load(path)
        : OperatingSystem.IsWindows() ? NativeLibrary.Load(Path.Combine(Environment.GetEnvironmentVariable("VCPKG_ROOT")!, "installed", "x64-windows", "bin", "avif.dll"))
        : NativeLibrary.Load("libavif.so.16"));

    public static void RequireOrSkip() => AvifRgbOracle.RequireOrSkip();

    /// <summary>Decodes every frame; throws with libavif's message when it refuses the file.</summary>
    public static Result Decode(byte[] file)
    {
        nint lib = Library.Value;
        var create = (delegate* unmanaged<byte*>)NativeLibrary.GetExport(lib, "avifDecoderCreate");
        var destroy = (delegate* unmanaged<byte*, void>)NativeLibrary.GetExport(lib, "avifDecoderDestroy");
        var setMemory = (delegate* unmanaged<byte*, byte*, nuint, int>)NativeLibrary.GetExport(lib, "avifDecoderSetIOMemory");
        var parse = (delegate* unmanaged<byte*, int>)NativeLibrary.GetExport(lib, "avifDecoderParse");
        var next = (delegate* unmanaged<byte*, int>)NativeLibrary.GetExport(lib, "avifDecoderNextImage");
        var message = (delegate* unmanaged<int, byte*>)NativeLibrary.GetExport(lib, "avifResultToString");
        var plane = (delegate* unmanaged<byte*, int, byte*>)NativeLibrary.GetExport(lib, "avifImagePlane");
        var rowBytes = (delegate* unmanaged<byte*, int, uint>)NativeLibrary.GetExport(lib, "avifImagePlaneRowBytes");
        var planeWidth = (delegate* unmanaged<byte*, int, uint>)NativeLibrary.GetExport(lib, "avifImagePlaneWidth");
        var planeHeight = (delegate* unmanaged<byte*, int, uint>)NativeLibrary.GetExport(lib, "avifImagePlaneHeight");
        void Check(int rc, string what)
        {
            if (rc != 0) throw new InvalidDataException($"libavif {AvifRgbOracle.Version} {what}: {Marshal.PtrToStringUTF8((nint)message(rc))}");
        }

        byte* decoder = create();
        try
        {
            fixed (byte* data = file)
            {
                Check(setMemory(decoder, data, (nuint)file.Length), "io");
                Check(parse(decoder), "parse");
                byte* image = *(byte**)(decoder + DecImage);
                int depth = *(int*)(image + ImgDepth);
                var frames = new List<Frame>();
                for (int i = 0, count = *(int*)(decoder + DecImageCount); i < count; i++)
                {
                    Check(next(decoder), $"frame {i}");
                    var planes = new List<ushort[]>();
                    for (int c = 0; c < 3; c++)
                    {
                        if (Copy(image, c) is { } p) planes.Add(p);
                    }
                    frames.Add(new([.. planes], Copy(image, 3), *(double*)(decoder + DecTimingDuration)));
                }
                byte[] Block(int offset) => new ReadOnlySpan<byte>(*(byte**)(image + offset), checked((int)*(nuint*)(image + offset + 8))).ToArray();
                uint flags = *(uint*)(image + ImgTransformFlags);
                return new(*(int*)(image + ImgWidth), *(int*)(image + ImgHeight), depth, *(int*)(image + ImgFormat), *(int*)(image + ImgRange) == 1,
                    *(int*)(image + ImgAlphaPremultiplied) != 0, Block(ImgIcc), *(ushort*)(image + ImgPrimaries), *(ushort*)(image + ImgTransfer),
                    *(ushort*)(image + ImgMatrix), *(ushort*)(image + ImgClli), *(ushort*)(image + ImgClli + 2),
                    (flags & 4) != 0 ? image[ImgIrot] : 0, (flags & 8) != 0 ? image[ImgImir] : -1, Block(ImgExif), Block(ImgXmp),
                    *(int*)(decoder + DecRepetitionCount), frames);

                ushort[]? Copy(byte* img, int channel)
                {
                    byte* p = plane(img, channel);
                    if (p == null) return null;
                    int w = (int)planeWidth(img, channel), h = (int)planeHeight(img, channel);
                    uint stride = rowBytes(img, channel);
                    var result = new ushort[w * h];
                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                            result[y * w + x] = depth > 8 ? ((ushort*)(p + y * stride))[x] : p[y * stride + x];
                    }
                    return result;
                }
            }
        }
        finally
        {
            destroy(decoder);
        }
    }
}
