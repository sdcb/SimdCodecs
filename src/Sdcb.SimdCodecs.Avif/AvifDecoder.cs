using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif.Av1;
using Sdcb.SimdCodecs.Avif.Isobmff;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>
/// Decoded canvas planes prior to colour conversion and transformative properties (for plane-exact oracle testing).
/// </summary>
internal sealed class AvifDecodedPlanes
{
    internal required int Width { get; init; }
    internal required int Height { get; init; }
    internal required int BitDepth { get; init; }
    internal required int SubsamplingX { get; init; }
    internal required int SubsamplingY { get; init; }
    internal required bool Monochrome { get; init; }
    internal required ushort[] Y { get; init; }
    internal ushort[]? Cb { get; init; }
    internal ushort[]? Cr { get; init; }
    internal ushort[]? Alpha { get; init; }
    internal int AlphaBitDepth { get; init; }
    internal bool AlphaFullRange { get; init; } = true;
    internal int MatrixCoefficients { get; init; } = 2;
    internal bool FullRange { get; init; }
    internal int ColourPrimaries { get; init; } = 2;
    internal int ChromaSamplePosition { get; init; }
    internal bool IsPremultiplied { get; init; }
}

/// <summary>
/// Pure-managed AVIF decoder (ISO/IEC 23008-12 / AOM AVIF v1.1.0).
/// </summary>
public static partial class AvifDecoder
{
    /// <summary>
    /// Reads the container metadata of an AVIF file without decoding any AV1 payload.
    /// </summary>
    public static AvifInfo ReadInfo(ReadOnlySpan<byte> data)
    {
        int frameCount = 1;
        if (AvifSequence.TryParse(data, out var seq) && seq.FrameCount > 0)
            frameCount = seq.FrameCount;

        var container = AvifContainer.Parse(data);
        EnsureCanvasDimensions(data, container);
        var (width, height) = container.DisplaySize();
        return new AvifInfo
        {
            Width = width,
            Height = height,
            BitDepth = container.BitDepth,
            HasAlpha = container.HasAlpha,
            FrameCount = frameCount,
            TileCount = container.TileCount,
            IccProfile = container.IccProfile,
            Orientation = ImageOrientation.Normal,
        };
    }

    /// <summary>
    /// Decodes an AVIF image to a newly allocated RGBA8 <see cref="AvifImage"/>.
    /// </summary>
    public static AvifImage Decode(ReadOnlySpan<byte> data)
    {
        var container = AvifContainer.Parse(data);
        return DecodeContainer(data, container);
    }

    /// <summary>
    /// Decodes an AVIF image into a caller-supplied RGBA8 buffer.
    /// </summary>
    public static (int Width, int Height) DecodeTo(ReadOnlySpan<byte> data, Span<byte> rgbaDestination)
    {
        var container = AvifContainer.Parse(data);
        EnsureCanvasDimensions(data, container);
        var (width, height) = container.DisplaySize();
        long needed = (long)width * height * 4;
        if (rgbaDestination.Length < needed)
            throw new ArgumentException($"The destination needs {needed} bytes for a {width}x{height} image.", nameof(rgbaDestination));
        DecodeContainerToRgba8(data, container, rgbaDestination, width, height);
        return (width, height);
    }

    internal static int EnsureFitsOneBuffer(int width, int height, int bytesPerPixel)
    {
        long bytes = (long)width * height * bytesPerPixel;
        if (bytes > Array.MaxLength)
        {
            throw new InvalidDataException(
                $"The {width}x{height} image needs {bytes} bytes ({bytesPerPixel} Bpp), which exceeds a single .NET array (~2 GB). " +
                "Decode with DecodeOptions.ScaleDenominator, DecodeOptions.Region, or OpenRowReader.");
        }
        return (int)bytes;
    }

    internal static AvifImage DecodeContainer(ReadOnlySpan<byte> data, AvifContainer container)
    {
        EnsureCanvasDimensions(data, container);
        var (width, height) = container.DisplaySize();
        byte[] pixels = new byte[EnsureFitsOneBuffer(width, height, 4)];
        int bitDepth = DecodeContainerToRgba8(data, container, pixels, width, height);
        return new AvifImage(width, height, pixels, bitDepth, container.HasAlpha, container.IccProfile);
    }


    internal static int DecodeContainerToRgba8(ReadOnlySpan<byte> data, AvifContainer container, Span<byte> destination, int outW, int outH, CancellationToken cancellationToken = default)
    {
        EnsureCanvasDimensions(data, container);
        CheckOutputSize(container, outW, outH);
        return DecodeContainerRgba(data, container, AvifRgbOutput.Rgba8, destination, outW * 4, region: null, convertTo: null, cancellationToken);
    }

    internal static int DecodeContainerToRgba16(ReadOnlySpan<byte> data, AvifContainer container, Span<ushort> destination, int outW, int outH, CancellationToken cancellationToken = default)
    {
        EnsureCanvasDimensions(data, container);
        CheckOutputSize(container, outW, outH);
        return DecodeContainerRgba(data, container, AvifRgbOutput.Rgba16, MemoryMarshal.AsBytes(destination), outW * 8, region: null, convertTo: null, cancellationToken);
    }

    private static void CheckOutputSize(AvifContainer container, int outW, int outH)
    {
        var (w, h) = container.DisplaySize();
        if (w != outW || h != outH)
            throw new InvalidDataException("AVIF decoded dimensions do not match canvas.");
    }

    internal static byte[] ResolveItemBytes(ReadOnlySpan<byte> data, ItemContainer items, ItemContainer.Item tile)
    {
        long len = ItemContainer.GetItemLength(tile);
        if (len <= 0 || len > data.Length)
            throw new InvalidDataException("AVIF item payload has invalid size.");
        byte[] buf = new byte[len];
        items.Resolve(data, tile, buf);
        return buf;
    }

    internal static void RunParallel(Action parallelAction)
    {
        try
        {
            parallelAction();
        }
        catch (AggregateException ex)
        {
            var inner = ex.Flatten().InnerExceptions;
            foreach (var e in inner)
            {
                if (e is InvalidDataException ide)
                    throw new InvalidDataException(ide.Message, ide);
            }
            ExceptionDispatchInfo.Capture(inner[0]).Throw();
            throw;
        }
    }


    /// <summary>
    /// Decodes the primary image's Y/Cb/Cr (and optional Alpha) planes on the canvas, before colour conversion
    /// and transformative properties (<c>clap</c>/<c>irot</c>/<c>imir</c>).
    /// </summary>
    internal static AvifDecodedPlanes DecodePlanes(ReadOnlySpan<byte> data)
    {
        var container = AvifContainer.Parse(data);
        return DecodePlanes(data, container);
    }

    internal static AvifDecodedPlanes DecodePlanes(ReadOnlySpan<byte> data, AvifContainer container)
    {
        if (container.Overlay is not null)
            throw new InvalidDataException("Planar YCbCr output is not defined for an 'iovl' overlay image.");
        if ((long)container.Primary.CanvasWidth * container.Primary.CanvasHeight > AvifContainer.MaxPixels)
            throw new InvalidDataException($"The {container.Primary.CanvasWidth}x{container.Primary.CanvasHeight} AVIF canvas exceeds the planar decode pixel limit.");
        var primaryPics = DecodePlanTiles(data, container.Items, container.Primary);
        Av1Picture[]? alphaPics = null;
        try
        {
            var first = primaryPics[0];

            if (container.Primary.CanvasWidth == 0 || container.Primary.CanvasHeight == 0)
            {
                container.Primary.CanvasWidth = first.Width;
                container.Primary.CanvasHeight = first.Height;
            }

            int canvasW = container.Primary.CanvasWidth;
            int canvasH = container.Primary.CanvasHeight;
            ValidateGridTiles(container.Primary, primaryPics, canvasW, canvasH);

            int subX = first.Monochrome ? 1 : first.SubsamplingX;
            int subY = first.Monochrome ? 1 : first.SubsamplingY;
            var yPlane = ComposePlane(primaryPics, container.Primary, planeIdx: 0, canvasW, canvasH, 0, 0);
            ushort[]? cbPlane = null;
            ushort[]? crPlane = null;
            if (!first.Monochrome)
            {
                cbPlane = ComposePlane(primaryPics, container.Primary, planeIdx: 1, canvasW, canvasH, subX, subY);
                crPlane = ComposePlane(primaryPics, container.Primary, planeIdx: 2, canvasW, canvasH, subX, subY);
            }

            ushort[]? alphaPlane = null;
            int alphaBitDepth = first.BitDepth;
            bool alphaFullRange = true;
            if (container.Alpha is { } alphaPlan)
            {
                alphaPics = DecodePlanTiles(data, container.Items, alphaPlan);
                var firstAlpha = alphaPics[0];
                if (alphaPlan.CanvasWidth == 0 || alphaPlan.CanvasHeight == 0)
                {
                    alphaPlan.CanvasWidth = firstAlpha.Width;
                    alphaPlan.CanvasHeight = firstAlpha.Height;
                }
                if (alphaPlan.CanvasWidth != canvasW || alphaPlan.CanvasHeight != canvasH)
                    throw new InvalidDataException($"AVIF alpha canvas {alphaPlan.CanvasWidth}x{alphaPlan.CanvasHeight} does not match primary {canvasW}x{canvasH}.");

                ValidateGridTiles(alphaPlan, alphaPics, canvasW, canvasH);
                alphaPlane = ComposePlane(alphaPics, alphaPlan, planeIdx: 0, canvasW, canvasH, 0, 0);
                alphaBitDepth = firstAlpha.BitDepth;
                alphaFullRange = firstAlpha.FullRange;
            }

            int matrix = container.NclxColour is { } nclx ? nclx.MatrixCoefficients : first.MatrixCoefficients;
            bool fullRange = container.NclxColour is { } nclx2 ? nclx2.FullRange : first.FullRange;
            int primaries = container.NclxColour is { } nclx3 ? nclx3.ColourPrimaries : first.ColorPrimaries;

            return new AvifDecodedPlanes
            {
                Width = canvasW,
                Height = canvasH,
                BitDepth = first.BitDepth,
                SubsamplingX = first.SubsamplingX,
                SubsamplingY = first.SubsamplingY,
                Monochrome = first.Monochrome,
                Y = yPlane,
                Cb = cbPlane,
                Cr = crPlane,
                Alpha = alphaPlane,
                AlphaBitDepth = alphaBitDepth,
                AlphaFullRange = alphaFullRange,
                MatrixCoefficients = matrix,
                FullRange = fullRange,
                ColourPrimaries = primaries,
                ChromaSamplePosition = first.ChromaSamplePosition,
                IsPremultiplied = container.IsPremultiplied,
            };
        }
        finally
        {
            foreach (var p in primaryPics) p?.Dispose();
            if (alphaPics is not null)
                foreach (var p in alphaPics) p?.Dispose();
        }
    }

    internal static void EnsureCanvasDimensions(ReadOnlySpan<byte> data, AvifContainer container)
    {
        if (container.Overlay is not null)
            return;
        if (container.Primary.CanvasWidth > 0 && container.Primary.CanvasHeight > 0)
            return;

        // Fallback when 'ispe' is absent on a single 'av01' item: read dimensions from sequence header OBU.
        var seq = TryReadSequenceHeader(data, container)
            ?? throw new InvalidDataException("AV1 item has no sequence header.");
        container.Primary.CanvasWidth = seq.MaxFrameWidth;
        container.Primary.CanvasHeight = seq.MaxFrameHeight;
    }

    internal static Av1SequenceHeader? TryReadSequenceHeader(ReadOnlySpan<byte> data, AvifContainer container)
    {
        if (container.Overlay is not null)
        {
            return container.Overlay.Layers.Count > 0
                ? TryReadSequenceHeader(data, container.Overlay.Layers[0].Image)
                : null;
        }
        if (container.Primary.Tiles.Count == 0)
            return null;

        var tile = container.Primary.Tiles[0];
        var cfg = container.Primary.TileConfigs[0];
        if (cfg.ConfigObusLength > 0)
        {
            var cfgSpan = data.Slice(cfg.ConfigObusOffset, cfg.ConfigObusLength);
            foreach (var obu in Av1ObuParser.ParseAll(cfgSpan))
            {
                if (obu.Type == Av1Constants.ObuSequenceHeader)
                    return Av1SequenceHeader.Parse(cfgSpan.Slice(obu.PayloadOffset, obu.PayloadLength));
            }
        }

        long len = ItemContainer.GetItemLength(tile);
        if (len <= 0 || len > data.Length)
            throw new InvalidDataException("Invalid AV1 item payload length.");
        // Sequence header OBU is always near the start of the item; resolve up to first 4 KB when possible, or full item if small.
        var buf = new byte[len];
        container.Items.Resolve(data, tile, buf);
        foreach (var obu in Av1ObuParser.ParseAll(buf))
        {
            if (obu.Type == Av1Constants.ObuSequenceHeader)
                return Av1SequenceHeader.Parse(buf.AsSpan(obu.PayloadOffset, obu.PayloadLength));
        }
        return null;
    }

    private static Av1Picture[] DecodePlanTiles(ReadOnlySpan<byte> data, ItemContainer items, AvifContainer.ImagePlan plan)
    {
        int count = plan.Tiles.Count;
        var payloads = new byte[count][];
        var configObus = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            long len = ItemContainer.GetItemLength(plan.Tiles[i]);
            if (len <= 0 || len > data.Length)
                throw new InvalidDataException("AVIF item payload has invalid size.");
            payloads[i] = new byte[len];
            items.Resolve(data, plan.Tiles[i], payloads[i]);

            var cfg = plan.TileConfigs[i];
            configObus[i] = cfg.ConfigObusLength > 0
                ? data.Slice(cfg.ConfigObusOffset, cfg.ConfigObusLength).ToArray()
                : [];
        }

        var pictures = new Av1Picture[count];
        if (count == 1)
        {
            pictures[0] = Av1FrameDecoder.DecodeStill(payloads[0], configObus[0]);
            return pictures;
        }

        try
        {
            Parallel.For(0, count, AvifDiagnostics.ParallelOptions, i =>
            {
                pictures[i] = Av1FrameDecoder.DecodeStill(payloads[i], configObus[i]);
            });
        }
        catch (AggregateException ex)
        {
            var inner = ex.Flatten().InnerExceptions;
            foreach (var e in inner)
            {
                if (e is InvalidDataException ide)
                    throw new InvalidDataException(ide.Message, ide);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner[0]).Throw();
            throw;
        }
        return pictures;
    }

    private static void ValidateGridTiles(AvifContainer.ImagePlan plan, Av1Picture[] pics, int canvasW, int canvasH)
    {
        var first = pics[0];
        int tileW = first.Width;
        int tileH = first.Height;
        foreach (var p in pics)
        {
            if (p.Width != tileW || p.Height != tileH || p.BitDepth != first.BitDepth ||
                p.Monochrome != first.Monochrome || p.SubsamplingX != first.SubsamplingX || p.SubsamplingY != first.SubsamplingY)
            {
                throw new InvalidDataException("AVIF grid tiles differ in dimensions, bit depth, or subsampling.");
            }
        }
        if ((long)tileW * plan.GridColumns < canvasW || (long)tileH * plan.GridRows < canvasH)
            throw new InvalidDataException("AVIF grid tiles do not cover the output canvas.");
    }

    private static ushort[] ComposePlane(Av1Picture[] pics, AvifContainer.ImagePlan plan, int planeIdx, int canvasW, int canvasH, int subX, int subY)
    {
        int outW = (canvasW + subX) >> subX;
        int outH = (canvasH + subY) >> subY;
        var dst = new ushort[outW * outH];
        int tileW = pics[0].Width;
        int tileH = pics[0].Height;
        int tilePlaneW = pics[0].OutputPlaneWidth(planeIdx);
        int tilePlaneH = pics[0].OutputPlaneHeight(planeIdx);

        for (int i = 0; i < pics.Length; i++)
        {
            int gx = i % plan.GridColumns;
            int gy = i / plan.GridColumns;
            int dstX0 = (gx * tileW) >> subX;
            int dstY0 = (gy * tileH) >> subY;
            if (dstX0 >= outW || dstY0 >= outH) continue;
            int copyW = Math.Min(tilePlaneW, outW - dstX0);
            int copyH = Math.Min(tilePlaneH, outH - dstY0);

            CopyPlaneRows(pics[i], planeIdx, copyW, copyH, dst, dstY0 * outW + dstX0, outW);
        }
        return dst;
    }

    /// <summary>
    /// Copies the top-left <paramref name="width"/> × <paramref name="height"/> samples of a picture's plane into a
    /// 16-bit plane at <paramref name="dstOffset"/> (rows <paramref name="dstStride"/> apart), widening byte samples.
    /// </summary>
    internal static void CopyPlaneRows(Av1Picture pic, int planeIdx, int width, int height, ushort[] dst, int dstOffset, int dstStride)
    {
        int srcStride = pic.PlaneStrides[planeIdx];
        if (pic.BytePlanes)
            CopyPlaneRows(pic.PlanesOf<byte>()[planeIdx], srcStride, width, height, dst, dstOffset, dstStride);
        else
            CopyPlaneRows(pic.PlanesOf<ushort>()[planeIdx], srcStride, width, height, dst, dstOffset, dstStride);
    }

    /// <summary>Copies a plane of sample type <typeparamref name="T"/> into a 16-bit plane, as the picture overload does.</summary>
    internal static void CopyPlaneRows<T>(T[] src, int srcStride, int width, int height, ushort[] dst, int dstOffset, int dstStride)
        where T : unmanaged
    {
        for (int y = 0; y < height; y++)
            AvifColor.WidenRow<T>(src.AsSpan(y * srcStride, width), dst.AsSpan(dstOffset + y * dstStride, width));
    }

    internal static (int A, int B, int C, int D, int E, int F) ComposeAffine(List<AvifContainer.Transform> transforms, int width, int height)
    {
        int a = 1, b = 0, c = 0, d = 0, e = 1, f = 0;
        foreach (var t in transforms)
        {
            switch (t.Type)
            {
                case AvifContainer.PropClap:
                {
                    var (x0, y0, w, h) = AvifContainer.ClapRectangle(t.Clap!, width, height);
                    c -= x0;
                    f -= y0;
                    width = w;
                    height = h;
                    break;
                }
                case AvifContainer.PropIrot:
                    switch (t.A)
                    {
                        case 1:
                            (a, b, c, d, e, f) = (d, e, f, -a, -b, width - 1 - c);
                            (width, height) = (height, width);
                            break;
                        case 2:
                            (a, b, c, d, e, f) = (-a, -b, width - 1 - c, -d, -e, height - 1 - f);
                            break;
                        case 3:
                            (a, b, c, d, e, f) = (-d, -e, height - 1 - f, a, b, c);
                            (width, height) = (height, width);
                            break;
                    }
                    break;
                case AvifContainer.PropImir:
                    // ISO/IEC 23008-12:2022 §6.5.12 / AOM AVIF: axis 0 = horizontal axis (top<->bottom), axis 1 = vertical axis (left<->right).
                    if (t.A == 0) (d, e, f) = (-d, -e, height - 1 - f);
                    else (a, b, c) = (-a, -b, width - 1 - c);
                    break;
            }
        }
        return (a, b, c, d, e, f);
    }


    private static void RenderOverlayRgba8(ReadOnlySpan<byte> data, AvifContainer container, Span<byte> destination, int outW, int outH, CancellationToken cancellationToken)
    {
        var ov = container.Overlay!;
        int cw = ov.CanvasWidth;
        int ch = ov.CanvasHeight;
        bool hasTransforms = container.Transforms.Count > 0;
        byte[]? canvasArr = hasTransforms ? new byte[checked((long)cw * ch * 4)] : null;
        Span<byte> canvas = hasTransforms ? canvasArr : destination;

        byte fr = (byte)(ov.FillR >> 8);
        byte fg = (byte)(ov.FillG >> 8);
        byte fb = (byte)(ov.FillB >> 8);
        byte fa = (byte)(ov.FillA >> 8);
        for (int i = 0; i < cw * ch; i++)
        {
            int p = i * 4;
            canvas[p] = fr;
            canvas[p + 1] = fg;
            canvas[p + 2] = fb;
            canvas[p + 3] = fa;
        }

        foreach (var layer in ov.Layers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCanvasDimensions(data, layer.Image);
            var (lw, lh) = layer.Image.DisplaySize();
            var layerBuf = new byte[checked((long)lw * lh * 4)];
            DecodeContainerToRgba8(data, layer.Image, layerBuf, lw, lh, cancellationToken);

            int x0 = Math.Max(0, layer.HorizontalOffset);
            int y0 = Math.Max(0, layer.VerticalOffset);
            int x1 = Math.Min(cw, layer.HorizontalOffset + lw);
            int y1 = Math.Min(ch, layer.VerticalOffset + lh);
            for (int y = y0; y < y1; y++)
            {
                int sy = y - layer.VerticalOffset;
                for (int x = x0; x < x1; x++)
                {
                    int sx = x - layer.HorizontalOffset;
                    int srcOff = (sy * lw + sx) * 4;
                    int dstOff = (y * cw + x) * 4;
                    byte sa = layerBuf[srcOff + 3];
                    if (sa == 255)
                    {
                        canvas[dstOff] = layerBuf[srcOff];
                        canvas[dstOff + 1] = layerBuf[srcOff + 1];
                        canvas[dstOff + 2] = layerBuf[srcOff + 2];
                        canvas[dstOff + 3] = 255;
                    }
                    else if (sa > 0)
                    {
                        int inv = 255 - sa;
                        int da = canvas[dstOff + 3];
                        int oa = sa + ((da * inv + 127) / 255);
                        if (oa > 0)
                        {
                            canvas[dstOff] = (byte)((layerBuf[srcOff] * sa * 255 + canvas[dstOff] * da * inv + oa * 127) / (oa * 255));
                            canvas[dstOff + 1] = (byte)((layerBuf[srcOff + 1] * sa * 255 + canvas[dstOff + 1] * da * inv + oa * 127) / (oa * 255));
                            canvas[dstOff + 2] = (byte)((layerBuf[srcOff + 2] * sa * 255 + canvas[dstOff + 2] * da * inv + oa * 127) / (oa * 255));
                        }
                        canvas[dstOff + 3] = (byte)oa;
                    }
                }
            }
        }

        if (hasTransforms)
        {
            var (a, b, c, d, e, f) = ComposeAffine(container.Transforms, cw, ch);
            for (int y = 0; y < ch; y++)
            {
                for (int x = 0; x < cw; x++)
                {
                    int ox = a * x + b * y + c;
                    int oy = d * x + e * y + f;
                    if ((uint)ox >= (uint)outW || (uint)oy >= (uint)outH) continue;
                    int srcOff = (y * cw + x) * 4;
                    int dstOff = (oy * outW + ox) * 4;
                    destination[dstOff] = canvas[srcOff];
                    destination[dstOff + 1] = canvas[srcOff + 1];
                    destination[dstOff + 2] = canvas[srcOff + 2];
                    destination[dstOff + 3] = canvas[srcOff + 3];
                }
            }
        }
    }

    private static void RenderOverlayRgba16(ReadOnlySpan<byte> data, AvifContainer container, Span<ushort> destination, int outW, int outH, CancellationToken cancellationToken)
    {
        var ov = container.Overlay!;
        int cw = ov.CanvasWidth;
        int ch = ov.CanvasHeight;
        bool hasTransforms = container.Transforms.Count > 0;
        ushort[]? canvasArr = hasTransforms ? new ushort[checked((long)cw * ch * 4)] : null;
        Span<ushort> canvas = hasTransforms ? canvasArr : destination;

        for (int i = 0; i < cw * ch; i++)
        {
            int p = i * 4;
            canvas[p] = ov.FillR;
            canvas[p + 1] = ov.FillG;
            canvas[p + 2] = ov.FillB;
            canvas[p + 3] = ov.FillA;
        }

        foreach (var layer in ov.Layers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCanvasDimensions(data, layer.Image);
            var (lw, lh) = layer.Image.DisplaySize();
            var layerBuf = new ushort[checked((long)lw * lh * 4)];
            DecodeContainerToRgba16(data, layer.Image, layerBuf, lw, lh, cancellationToken);

            int x0 = Math.Max(0, layer.HorizontalOffset);
            int y0 = Math.Max(0, layer.VerticalOffset);
            int x1 = Math.Min(cw, layer.HorizontalOffset + lw);
            int y1 = Math.Min(ch, layer.VerticalOffset + lh);
            for (int y = y0; y < y1; y++)
            {
                int sy = y - layer.VerticalOffset;
                for (int x = x0; x < x1; x++)
                {
                    int sx = x - layer.HorizontalOffset;
                    int srcOff = (sy * lw + sx) * 4;
                    int dstOff = (y * cw + x) * 4;
                    ushort sa = layerBuf[srcOff + 3];
                    if (sa == 65535)
                    {
                        canvas[dstOff] = layerBuf[srcOff];
                        canvas[dstOff + 1] = layerBuf[srcOff + 1];
                        canvas[dstOff + 2] = layerBuf[srcOff + 2];
                        canvas[dstOff + 3] = 65535;
                    }
                    else if (sa > 0)
                    {
                        long inv = 65535 - sa;
                        long da = canvas[dstOff + 3];
                        long oa = sa + ((da * inv + 32767) / 65535);
                        if (oa > 0)
                        {
                            canvas[dstOff] = (ushort)((layerBuf[srcOff] * (long)sa * 65535 + canvas[dstOff] * da * inv + oa * 32767) / (oa * 65535));
                            canvas[dstOff + 1] = (ushort)((layerBuf[srcOff + 1] * (long)sa * 65535 + canvas[dstOff + 1] * da * inv + oa * 32767) / (oa * 65535));
                            canvas[dstOff + 2] = (ushort)((layerBuf[srcOff + 2] * (long)sa * 65535 + canvas[dstOff + 2] * da * inv + oa * 32767) / (oa * 65535));
                        }
                        canvas[dstOff + 3] = (ushort)oa;
                    }
                }
            }
        }

        if (hasTransforms)
        {
            var (a, b, c, d, e, f) = ComposeAffine(container.Transforms, cw, ch);
            for (int y = 0; y < ch; y++)
            {
                for (int x = 0; x < cw; x++)
                {
                    int ox = a * x + b * y + c;
                    int oy = d * x + e * y + f;
                    if ((uint)ox >= (uint)outW || (uint)oy >= (uint)outH) continue;
                    int srcOff = (y * cw + x) * 4;
                    int dstOff = (oy * outW + ox) * 4;
                    destination[dstOff] = canvas[srcOff];
                    destination[dstOff + 1] = canvas[srcOff + 1];
                    destination[dstOff + 2] = canvas[srcOff + 2];
                    destination[dstOff + 3] = canvas[srcOff + 3];
                }
            }
        }
    }
}
