using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Abstractions.CodecSupport;
using Sdcb.SimdCodecs.Avif.Av1;
using Sdcb.SimdCodecs.Avif.Isobmff;

namespace Sdcb.SimdCodecs.Avif;

public static partial class AvifDecoder
{
    /// <summary>
    /// Decodes the image of <paramref name="container"/>, or the rectangle <paramref name="region"/> of it (display
    /// coordinates: after <c>clap</c> / <c>irot</c> / <c>imir</c>), to RGBA into <paramref name="destination"/> (rows
    /// <paramref name="stride"/> bytes apart, the region's size), converting each row to <paramref name="convertTo"/>
    /// when given (no transforms only). Only the grid cells the region needs are decoded: the cells it covers and,
    /// for subsampled chroma, the ones within <see cref="ChromaMargin"/> pixels of it. Returns the bit depth.
    /// </summary>
    internal static int DecodeContainerRgba(ReadOnlySpan<byte> data, AvifContainer container, AvifRgbOutput output,
        Span<byte> destination, int stride, PixelRect? region, PixelFormat? convertTo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureCanvasDimensions(data, container);
        var (displayW, displayH) = container.DisplaySize();
        var rect = region ?? new PixelRect(0, 0, displayW, displayH);
        if (!rect.FitsIn(displayW, displayH))
            throw new ArgumentException("The region is not inside the image.", nameof(region));
        if (container.Overlay is not null)
            return RenderOverlayRegion(data, container, output, destination, stride, rect, convertTo, cancellationToken);

        var plan = container.Primary;
        if (plan.Tiles.Count == 0)
            throw new InvalidDataException("The AVIF image has no coded tiles.");
        int canvasW = plan.CanvasWidth, canvasH = plan.CanvasHeight;
        var (a, b, c, d, e, f) = ComposeAffine(container.Transforms, canvasW, canvasH);
        var placement = new AvifPlacement(a, b, c, d, e, f, displayW, displayH).Cut(rect);
        if (convertTo is not null && !placement.KeepsRows)
            throw new InvalidOperationException("Rows are converted only when the placement keeps them.");
        var preimage = placement.Preimage(canvasW, canvasH);

        if (plan.Tiles.Count > 1 && container.Alpha is null)
            return DecodeGridStreaming(data, container, output, destination, stride, placement, preimage, convertTo);
        return DecodeAllCells(data, container, output, destination, stride, placement, preimage, convertTo);
    }

    /// <summary>
    /// How far outside a rectangle a render of subsampled chroma reads, in luma pixels: a row's chroma starts at the
    /// even column at or before its first pixel and takes one chroma sample before that and one past its end (each
    /// two luma columns), so columns x0 − 3 to x1 + 2; vertically it takes the chroma rows either side, luma rows
    /// y0 − 2 to y1 + 1.
    /// </summary>
    internal const int ChromaMargin = 4;

    /// <summary>
    /// Which cells of <paramref name="plan"/> a render of canvas rectangle <paramref name="rect"/> needs, widened by
    /// <paramref name="margin"/> pixels; every cell when the tile size is not declared.
    /// </summary>
    private static bool[] NeededCells(ReadOnlySpan<byte> data, AvifContainer container, AvifContainer.ImagePlan plan,
        (int X0, int Y0, int X1, int Y1) rect, int margin, out (int Width, int Height)? tileSize)
    {
        int count = plan.Tiles.Count;
        var needed = new bool[count];
        tileSize = count > 1 ? container.TileSize(data, plan) : null;
        if (tileSize is not { } t)
        {
            Array.Fill(needed, true);
            return needed;
        }
        int x0 = rect.X0 - margin, y0 = rect.Y0 - margin, x1 = rect.X1 + margin, y1 = rect.Y1 + margin;
        for (int i = 0; i < count; i++)
        {
            long cx = (long)(i % plan.GridColumns) * t.Width, cy = (long)(i / plan.GridColumns) * t.Height;
            needed[i] = cx < x1 && cx + t.Width > x0 && cy < y1 && cy + t.Height > y0;
        }
        return needed;
    }

    /// <summary>Resolves the payload and config OBUs of the needed cells (others stay null).</summary>
    private static (byte[]?[] Payloads, byte[]?[] Configs) ResolveCells(ReadOnlySpan<byte> data, ItemContainer items,
        AvifContainer.ImagePlan plan, bool[] needed)
    {
        int count = plan.Tiles.Count;
        var payloads = new byte[]?[count];
        var configs = new byte[]?[count];
        for (int i = 0; i < count; i++)
        {
            if (!needed[i])
                continue;
            payloads[i] = ResolveItemBytes(data, items, plan.Tiles[i]);
            var cfg = plan.TileConfigs[i];
            configs[i] = cfg.ConfigObusLength > 0 ? data.Slice(cfg.ConfigObusOffset, cfg.ConfigObusLength).ToArray() : [];
        }
        return (payloads, configs);
    }

    /// <summary>
    /// Checks a decoded cell against the first one (and, when cells were chosen by it, the declared tile size), and
    /// that the grid's cells cover the canvas. Subsampled cells must have even sizes, so that chroma columns and rows
    /// line up across them.
    /// </summary>
    internal static void CheckCell(Av1Picture pic, Av1Picture first, AvifContainer.ImagePlan plan, (int Width, int Height)? tileSize,
        int canvasW, int canvasH, bool lumaOnly)
    {
        if (pic.Width != first.Width || pic.Height != first.Height || pic.BitDepth != first.BitDepth ||
            pic.Monochrome != first.Monochrome || pic.SubsamplingX != first.SubsamplingX || pic.SubsamplingY != first.SubsamplingY)
            throw new InvalidDataException("AVIF grid tiles differ in dimensions, bit depth, or subsampling.");
        if (!ReferenceEquals(pic, first))
            return;
        if (tileSize is { } t && (t.Width != pic.Width || t.Height != pic.Height))
            throw new InvalidDataException($"An AVIF grid tile decodes to {pic.Width}x{pic.Height} but declares {t.Width}x{t.Height}.");
        if ((long)pic.Width * plan.GridColumns < canvasW || (long)pic.Height * plan.GridRows < canvasH)
            throw new InvalidDataException(plan.Tiles.Count > 1
                ? "AVIF grid tiles do not cover the output canvas."
                : "AVIF decoded dimensions do not match canvas.");
        if (plan.Tiles.Count > 1 && !pic.Monochrome && !lumaOnly && (pic.SubsamplingX | pic.SubsamplingY) != 0)
        {
            if ((((pic.Width & pic.SubsamplingX) | (pic.Height & pic.SubsamplingY)) & 1) != 0)
                throw new InvalidDataException("AVIF grid tiles with subsampled chroma must have even dimensions.");
            // A cell's render reads chroma of the cells next to it only (MIAF asks for tiles of 64 pixels or more).
            if (pic.Width < ChromaMargin || pic.Height < ChromaMargin)
                throw new InvalidDataException($"AVIF grid tiles of {pic.Width}x{pic.Height} with subsampled chroma are too small.");
        }
    }

    internal static AvifColorSetup SetupOf(AvifContainer container, Av1Picture first, Av1Picture? firstAlpha) => new(
        first.BitDepth,
        container.NclxColour is { } nclx ? nclx.MatrixCoefficients : first.MatrixCoefficients,
        container.NclxColour is { } nclx2 ? nclx2.FullRange : first.FullRange,
        container.NclxColour is { } nclx3 ? nclx3.ColourPrimaries : first.ColorPrimaries,
        first.ChromaSamplePosition,
        container.IsPremultiplied,
        firstAlpha?.BitDepth ?? 8,
        firstAlpha?.FullRange ?? true);

    /// <summary>
    /// Decodes every needed cell of the colour and alpha images at once, then renders the canvas rectangle in
    /// parallel rows.
    /// </summary>
    private static int DecodeAllCells(ReadOnlySpan<byte> data, AvifContainer container, AvifRgbOutput output,
        Span<byte> destination, int stride, in AvifPlacement placement, (int X0, int Y0, int X1, int Y1) rect, PixelFormat? convertTo)
    {
        var plan = container.Primary;
        var alphaPlan = container.Alpha;
        var cfg0 = plan.TileConfigs[0];
        int margin = cfg0.Monochrome || (cfg0.SubsamplingX | cfg0.SubsamplingY) == 0 ? 0 : ChromaMargin;
        bool[] needed = NeededCells(data, container, plan, rect, margin, out var tileSize);
        (int Width, int Height)? alphaTileSize = null;
        bool[]? alphaNeeded = alphaPlan is null ? null : NeededCells(data, container, alphaPlan, rect, 0, out alphaTileSize);

        var (payloads, configs) = ResolveCells(data, container.Items, plan, needed);
        var (alphaPayloads, alphaConfigs) = alphaPlan is null ? (null, null) : ResolveCells(data, container.Items, alphaPlan, alphaNeeded!);
        int colorCount = plan.Tiles.Count, alphaCount = alphaPlan?.Tiles.Count ?? 0;
        var pics = new Av1Picture?[colorCount];
        var alphaPics = new Av1Picture?[alphaCount];
        try
        {
            var jobs = new List<int>();
            for (int i = 0; i < colorCount; i++) if (needed[i]) jobs.Add(i);
            for (int i = 0; i < alphaCount; i++) if (alphaNeeded![i]) jobs.Add(colorCount + i);
            void Decode(int job)
            {
                if (job < colorCount)
                    pics[job] = Av1FrameDecoder.DecodeStill(payloads[job]!, configs[job]!);
                else
                    alphaPics[job - colorCount] = Av1FrameDecoder.DecodeStill(alphaPayloads![job - colorCount]!, alphaConfigs![job - colorCount]!);
            }
            if (jobs.Count == 1)
                Decode(jobs[0]);
            else
                RunParallel(() => Parallel.ForEach(jobs, AvifDiagnostics.ParallelOptions, Decode));

            if (jobs.Count == 0 || !needed.Contains(true))
                return cfg0.BitDepth;
            var first = pics.First(p => p is not null)!;
            if (plan.CanvasWidth == 0 || plan.CanvasHeight == 0)
            {
                plan.CanvasWidth = first.Width;
                plan.CanvasHeight = first.Height;
            }
            int canvasW = plan.CanvasWidth, canvasH = plan.CanvasHeight;
            foreach (var p in pics)
                if (p is not null) CheckCell(p, first, plan, tileSize, canvasW, canvasH, lumaOnly: false);
            Av1Picture? firstAlpha = null;
            if (alphaPlan is not null)
            {
                if (alphaPlan.CanvasWidth == 0 || alphaPlan.CanvasHeight == 0)
                {
                    var fa = alphaPics.First(p => p is not null)!;
                    alphaPlan.CanvasWidth = fa.Width;
                    alphaPlan.CanvasHeight = fa.Height;
                }
                if (alphaPlan.CanvasWidth != canvasW || alphaPlan.CanvasHeight != canvasH)
                    throw new InvalidDataException($"AVIF alpha canvas {alphaPlan.CanvasWidth}x{alphaPlan.CanvasHeight} does not match primary {canvasW}x{canvasH}.");
                firstAlpha = alphaPics.First(p => p is not null)!;
                foreach (var p in alphaPics)
                    if (p is not null) CheckCell(p, firstAlpha, alphaPlan, alphaTileSize, canvasW, canvasH, lumaOnly: true);
            }

            if ((AvifDiagnostics.Ablation & AvifAblation.SkipColor) != 0)
                return first.BitDepth;
            var setup = SetupOf(container, first, firstAlpha);
            bool alphaBytes = firstAlpha?.BytePlanes ?? first.BytePlanes;
            if (first.BytePlanes)
            {
                if (alphaBytes) RenderCells<byte, byte>(plan, pics, alphaPlan, alphaPics, setup, output, destination, stride, placement, rect, convertTo);
                else RenderCells<byte, ushort>(plan, pics, alphaPlan, alphaPics, setup, output, destination, stride, placement, rect, convertTo);
            }
            else
            {
                if (alphaBytes) RenderCells<ushort, byte>(plan, pics, alphaPlan, alphaPics, setup, output, destination, stride, placement, rect, convertTo);
                else RenderCells<ushort, ushort>(plan, pics, alphaPlan, alphaPics, setup, output, destination, stride, placement, rect, convertTo);
            }
            return first.BitDepth;
        }
        finally
        {
            foreach (var p in pics) p?.Dispose();
            foreach (var p in alphaPics) p?.Dispose();
        }
    }

    private static AvifCanvas<T> CanvasOf<T>(AvifContainer.ImagePlan plan, Av1Picture?[] pics, bool lumaOnly) where T : unmanaged
    {
        var first = pics.First(p => p is not null)!;
        var canvas = new AvifCanvas<T>(plan.CanvasWidth, plan.CanvasHeight, first.Width, first.Height,
            plan.GridColumns, plan.GridRows, first.SubsamplingX, first.SubsamplingY, first.Monochrome || lumaOnly);
        for (int i = 0; i < pics.Length; i++)
            if (pics[i] is { } p) canvas.SetCell(i, p);
        return canvas;
    }

    private static void RenderCells<TC, TA>(AvifContainer.ImagePlan plan, Av1Picture?[] pics, AvifContainer.ImagePlan? alphaPlan,
        Av1Picture?[] alphaPics, in AvifColorSetup setup, AvifRgbOutput output, Span<byte> destination, int stride,
        in AvifPlacement placement, (int X0, int Y0, int X1, int Y1) rect, PixelFormat? convertTo)
        where TC : unmanaged where TA : unmanaged
    {
        var color = CanvasOf<TC>(plan, pics, lumaOnly: false);
        var alpha = alphaPlan is null ? null : CanvasOf<TA>(alphaPlan, alphaPics, lumaOnly: true);
        var renderer = new AvifRenderer<TC, TA>(color, alpha, setup, output);
        renderer.Render(rect.X0, rect.Y0, rect.X1, rect.Y1, placement, destination, stride, parallel: rect.Y1 - rect.Y0 >= 64, convertTo);
    }

    /// <summary>
    /// A grid without alpha: decodes the needed cells in parallel and renders each target cell (one the rectangle
    /// covers) as soon as it and its needed neighbours are decoded, then releases every cell no later render reads.
    /// With subsampled chroma a cell's border pixels interpolate chroma of the eight cells around it, so those stay
    /// decoded until their last neighbour has rendered; peak memory is then a band of cells rather than the grid.
    /// </summary>
    private static int DecodeGridStreaming(ReadOnlySpan<byte> data, AvifContainer container, AvifRgbOutput output,
        Span<byte> destination, int stride, in AvifPlacement placement, (int X0, int Y0, int X1, int Y1) rect, PixelFormat? convertTo)
    {
        var plan = container.Primary;
        var cfg0 = plan.TileConfigs[0];
        bool subsampled = !cfg0.Monochrome && (cfg0.SubsamplingX | cfg0.SubsamplingY) != 0;
        bool[] needed = NeededCells(data, container, plan, rect, subsampled ? ChromaMargin : 0, out var tileSize);
        var (payloads, configs) = ResolveCells(data, container.Items, plan, needed);
        int firstIndex = Array.IndexOf(needed, true);
        if (firstIndex < 0)
            return cfg0.BitDepth;

        // The first cell decodes alone and fixes the cells' size and colour parameters for the rest.
        var first = Av1FrameDecoder.DecodeStill(payloads[firstIndex]!, configs[firstIndex]!);
        try
        {
            CheckCell(first, first, plan, tileSize, plan.CanvasWidth, plan.CanvasHeight, lumaOnly: false);
        }
        catch
        {
            first.Dispose();
            throw;
        }
        var setup = SetupOf(container, first, null);
        return first.BytePlanes
            ? StreamGrid<byte>(plan, first, firstIndex, payloads, configs, needed, tileSize, setup, output, destination, stride, placement, rect, convertTo)
            : StreamGrid<ushort>(plan, first, firstIndex, payloads, configs, needed, tileSize, setup, output, destination, stride, placement, rect, convertTo);
    }

    private static int StreamGrid<TC>(AvifContainer.ImagePlan plan, Av1Picture first, int firstIndex,
        byte[]?[] payloads, byte[]?[] configs, bool[] needed, (int Width, int Height)? tileSize, AvifColorSetup setup,
        AvifRgbOutput output, Span<byte> destination, int stride, AvifPlacement placement,
        (int X0, int Y0, int X1, int Y1) rect, PixelFormat? convertTo) where TC : unmanaged
    {
        int count = plan.Tiles.Count, cols = plan.GridColumns, rows = plan.GridRows;
        var pics = new Av1Picture?[count];
        pics[firstIndex] = first;
        try
        {
            StreamGridCore<TC>(plan, first, firstIndex, pics, payloads, configs, needed, tileSize, setup, output, destination, stride, placement, rect, convertTo);
        }
        finally
        {
            for (int i = 0; i < count; i++)
                Interlocked.Exchange(ref pics[i], null)?.Dispose();
        }
        return setup.BitDepth;
    }

    private static unsafe void StreamGridCore<TC>(AvifContainer.ImagePlan plan, Av1Picture first, int firstIndex, Av1Picture?[] pics,
        byte[]?[] payloads, byte[]?[] configs, bool[] needed, (int Width, int Height)? tileSize, AvifColorSetup setup,
        AvifRgbOutput output, Span<byte> destination, int stride, AvifPlacement placement,
        (int X0, int Y0, int X1, int Y1) rect, PixelFormat? convertTo) where TC : unmanaged
    {
        int count = plan.Tiles.Count, cols = plan.GridColumns, rows = plan.GridRows;
        int cellW = first.Width, cellH = first.Height;
        bool subsampled = !first.Monochrome && (first.SubsamplingX | first.SubsamplingY) != 0;
        var canvas = new AvifCanvas<TC>(plan.CanvasWidth, plan.CanvasHeight, cellW, cellH, cols, rows,
            first.SubsamplingX, first.SubsamplingY, first.Monochrome);
        var renderer = new AvifRenderer<TC, byte>(canvas, null, setup, output);
        bool skipColor = (AvifDiagnostics.Ablation & AvifAblation.SkipColor) != 0;

        // Target cells overlap the rectangle. A target waits for the needed cells around it (deps); a cell is released
        // once every target around it has rendered (users).
        var target = new bool[count];
        for (int i = 0; i < count; i++)
        {
            int cx = i % cols * cellW, cy = i / cols * cellH;
            target[i] = needed[i] && cx < rect.X1 && cx + cellW > rect.X0 && cy < rect.Y1 && cy + cellH > rect.Y0;
        }
        int reach = subsampled ? 1 : 0;
        var deps = new int[count];
        var users = new int[count];
        for (int i = 0; i < count; i++)
        {
            int gx = i % cols, gy = i / cols;
            for (int ny = Math.Max(gy - reach, 0); ny <= Math.Min(gy + reach, rows - 1); ny++)
            {
                for (int nx = Math.Max(gx - reach, 0); nx <= Math.Min(gx + reach, cols - 1); nx++)
                {
                    int n = ny * cols + nx;
                    if (target[i] && needed[n]) deps[i]++;
                    if (needed[i] && target[n]) users[i]++;
                }
            }
        }

        fixed (byte* dstBase = destination)
        {
            nint dstPtr = (nint)dstBase;
            int dstLen = destination.Length;

            void Release(int i)
            {
                canvas.ClearCell(i);
                Interlocked.Exchange(ref pics[i], null)?.Dispose();
            }

            void RenderTarget(int t)
            {
                if (!skipColor)
                {
                    int cx = t % cols * cellW, cy = t / cols * cellH;
                    var dst = new Span<byte>((byte*)dstPtr, dstLen);
                    renderer.Render(Math.Max(cx, rect.X0), Math.Max(cy, rect.Y0), Math.Min(cx + cellW, rect.X1), Math.Min(cy + cellH, rect.Y1),
                        placement, dst, stride, parallel: false, convertTo);
                }
                int gx = t % cols, gy = t / cols;
                for (int ny = Math.Max(gy - reach, 0); ny <= Math.Min(gy + reach, rows - 1); ny++)
                    for (int nx = Math.Max(gx - reach, 0); nx <= Math.Min(gx + reach, cols - 1); nx++)
                    {
                        int n = ny * cols + nx;
                        if (needed[n] && Interlocked.Decrement(ref users[n]) == 0)
                            Release(n);
                    }
            }

            void Decoded(int i, Av1Picture pic)
            {
                Volatile.Write(ref pics[i], pic);
                canvas.SetCell(i, pic);
                if (Volatile.Read(ref users[i]) == 0)
                {
                    Release(i); // no target reads it (the tile size was not declared, so every cell was decoded)
                    return;
                }
                int gx = i % cols, gy = i / cols;
                for (int ny = Math.Max(gy - reach, 0); ny <= Math.Min(gy + reach, rows - 1); ny++)
                    for (int nx = Math.Max(gx - reach, 0); nx <= Math.Min(gx + reach, cols - 1); nx++)
                    {
                        int n = ny * cols + nx;
                        if (target[n] && Interlocked.Decrement(ref deps[n]) == 0)
                            RenderTarget(n);
                    }
            }

            Decoded(firstIndex, first);
            var rest = new List<int>();
            for (int i = 0; i < count; i++)
                if (needed[i] && i != firstIndex) rest.Add(i);
            RunParallel(() => Parallel.ForEach(rest, AvifDiagnostics.ParallelOptions, i =>
            {
                var pic = Av1FrameDecoder.DecodeStill(payloads[i]!, configs[i]!);
                try
                {
                    CheckCell(pic, first, plan, tileSize, plan.CanvasWidth, plan.CanvasHeight, lumaOnly: false);
                }
                catch
                {
                    pic.Dispose();
                    throw;
                }
                Decoded(i, pic);
            }));
        }
    }

    /// <summary>An <c>iovl</c> overlay: rendered whole (8- or 16-bit), then the region copied out (and converted).</summary>
    private static int RenderOverlayRegion(ReadOnlySpan<byte> data, AvifContainer container, AvifRgbOutput output,
        Span<byte> destination, int stride, PixelRect rect, PixelFormat? convertTo, CancellationToken cancellationToken)
    {
        var (w, h) = container.DisplaySize();
        bool wide = output == AvifRgbOutput.Rgba16;
        int bpp = wide ? 8 : 4;
        byte[] full = new byte[EnsureFitsOneBuffer(w, h, bpp)];
        if (wide)
            RenderOverlayRgba16(data, container, MemoryMarshal.Cast<byte, ushort>(full.AsSpan()), w, h, cancellationToken);
        else
            RenderOverlayRgba8(data, container, full, w, h, cancellationToken);
        var source = wide ? PixelFormat.Rgba64 : PixelFormat.Rgba32;
        var format = convertTo ?? source;
        PixelConverter.Convert(full.AsSpan((rect.Y * w + rect.X) * bpp), w * bpp, source, destination, stride, format, rect.Width, rect.Height);
        return container.BitDepth;
    }

    /// <summary>
    /// Renders composed canvas planes (an animation frame's) through <paramref name="transforms"/> into an RGBA
    /// output of <paramref name="outW"/> × <paramref name="outH"/>.
    /// </summary>
    private static void RenderPlanes(List<AvifContainer.Transform> transforms, AvifDecodedPlanes planes, AvifRgbOutput output,
        Span<byte> destination, int outW, int outH)
    {
        if ((AvifDiagnostics.Ablation & AvifAblation.SkipColor) != 0)
            return;
        int w = planes.Width, h = planes.Height;
        var color = AvifCanvas<ushort>.Single(w, h, w, h, planes.SubsamplingX, planes.SubsamplingY, planes.Monochrome);
        color.SetCell(0, planes.Y, w, planes.Cb, planes.Cr, (w + planes.SubsamplingX) >> planes.SubsamplingX);
        AvifCanvas<ushort>? alpha = null;
        if (planes.Alpha is not null)
        {
            alpha = AvifCanvas<ushort>.Single(w, h, w, h, 0, 0, monochrome: true);
            alpha.SetCell(0, planes.Alpha, w, null, null, 0);
        }
        var setup = new AvifColorSetup(planes.BitDepth, planes.MatrixCoefficients, planes.FullRange, planes.ColourPrimaries,
            planes.ChromaSamplePosition, planes.IsPremultiplied, planes.AlphaBitDepth, planes.AlphaFullRange);
        var renderer = new AvifRenderer<ushort, ushort>(color, alpha, setup, output);
        var (a, b, c, d, e, f) = ComposeAffine(transforms, w, h);
        var placement = new AvifPlacement(a, b, c, d, e, f, outW, outH);
        var (x0, y0, x1, y1) = placement.Preimage(w, h);
        renderer.Render(x0, y0, x1, y1, placement, destination, outW * renderer.BytesPerPixel, parallel: y1 - y0 >= 64);
    }

    internal static void RenderRgba(List<AvifContainer.Transform> transforms, AvifDecodedPlanes planes, Span<byte> destination, int outW, int outH) =>
        RenderPlanes(transforms, planes, AvifRgbOutput.Rgba8, destination, outW, outH);

    internal static void RenderRgba16(List<AvifContainer.Transform> transforms, AvifDecodedPlanes planes, Span<ushort> destination, int outW, int outH) =>
        RenderPlanes(transforms, planes, AvifRgbOutput.Rgba16, MemoryMarshal.AsBytes(destination), outW, outH);

    /// <summary>
    /// Renders a whole decoded picture (no transforms, straight alpha) into a destination laid out by
    /// <see cref="PixelConverter.TryGetLayout"/>, row by row in parallel: each row is converted to RGBA8 (8-bit) or
    /// RGBA16 (deeper), then to <paramref name="format"/>, which is what rendering the whole image to RGBA and
    /// converting it gives. RGBA8 output renders straight into the destination (deeper samples through the fused
    /// kernel that keeps RGBA16's high bytes).
    /// </summary>
    internal static void RenderPictureInto(Av1Picture pic, Av1Picture? alphaPic, int matrixCoefficients, bool fullRange,
        int colourPrimaries, Span<byte> destination, int rowStride, PixelFormat format)
    {
        if ((AvifDiagnostics.Ablation & AvifAblation.SkipColor) != 0)
            return;
        bool alphaBytes = alphaPic?.BytePlanes ?? pic.BytePlanes;
        var setup = new AvifColorSetup(pic.BitDepth, matrixCoefficients, fullRange, colourPrimaries, pic.ChromaSamplePosition,
            false, alphaPic?.BitDepth ?? 8, alphaPic?.FullRange ?? true);
        if (pic.BytePlanes)
        {
            if (alphaBytes) RenderPictureCore<byte, byte>(pic, alphaPic, setup, destination, rowStride, format);
            else RenderPictureCore<byte, ushort>(pic, alphaPic, setup, destination, rowStride, format);
        }
        else
        {
            if (alphaBytes) RenderPictureCore<ushort, byte>(pic, alphaPic, setup, destination, rowStride, format);
            else RenderPictureCore<ushort, ushort>(pic, alphaPic, setup, destination, rowStride, format);
        }
    }

    private static void RenderPictureCore<TC, TA>(Av1Picture pic, Av1Picture? alphaPic, in AvifColorSetup setup,
        Span<byte> destination, int rowStride, PixelFormat format) where TC : unmanaged where TA : unmanaged
    {
        int w = pic.Width, h = pic.Height;
        var color = AvifCanvas<TC>.Single(w, h, w, h, pic.SubsamplingX, pic.SubsamplingY, pic.Monochrome);
        color.SetCell(0, pic);
        AvifCanvas<TA>? alpha = null;
        if (alphaPic is not null)
        {
            alpha = AvifCanvas<TA>.Single(w, h, alphaPic.Width, alphaPic.Height, 0, 0, monochrome: true);
            alpha.SetCell(0, alphaPic);
        }
        bool wide = pic.BitDepth > 8;
        var output = !wide ? AvifRgbOutput.Rgba8 : format == PixelFormat.Rgba32 ? AvifRgbOutput.Rgba8High : AvifRgbOutput.Rgba16;
        var renderer = new AvifRenderer<TC, TA>(color, alpha, setup, output);
        PixelFormat? convertTo = format == (output == AvifRgbOutput.Rgba16 ? PixelFormat.Rgba64 : PixelFormat.Rgba32) ? null : format;
        renderer.Render(0, 0, w, h, AvifPlacement.Identity(w, h), destination, rowStride, parallel: true, convertTo);
    }

    /// <summary>
    /// Decodes a multi-tile <c>grid</c> whose placement keeps rows directly into a <see cref="BoxDownscaler"/>-scaled
    /// destination buffer, streaming one tile-row band at a time so gigapixel grids never allocate a full-size raster.
    /// Returns false when the container cannot use the row-window path (single tile, overlay, rotated/mirrored, or
    /// undeclared tile size).
    /// </summary>
    internal static bool TryDecodeGridScaled(ReadOnlySpan<byte> data, AvifContainer container, PixelRect srcRect,
        int factor, PixelFormat nativeFormat, Span<byte> destination, int dstStride, CancellationToken cancellationToken)
    {
        if (container.Overlay is not null || container.Primary.Tiles.Count <= 1)
            return false;

        AvifContainer.ImagePlan plan = container.Primary;
        (int Width, int Height)? tileSize = container.TileSize(data, plan);
        if (tileSize is null)
            return false;

        (int Width, int Height)? alphaTileSize = null;
        if (container.Alpha is { Tiles.Count: > 1 } alphaPlan)
        {
            alphaTileSize = container.TileSize(data, alphaPlan);
            if (alphaTileSize is null)
                return false;
        }

        (int displayW, int displayH) = container.DisplaySize();
        int canvasW = plan.CanvasWidth;
        int canvasH = plan.CanvasHeight;
        (int a, int b, int c, int d, int e, int f) = ComposeAffine(container.Transforms, canvasW, canvasH);
        AvifPlacement basePlacement = new(a, b, c, d, e, f, displayW, displayH);
        if (!basePlacement.KeepsRows)
            return false;

        AvifPlacement cutPlacement = basePlacement.Cut(srcRect);
        (int x0, int y0, int x1, int y1) = cutPlacement.Preimage(canvasW, canvasH);
        if (x1 - x0 != srcRect.Width || y1 - y0 != srcRect.Height)
            return false;

        bool wide = container.BitDepth > 8;
        bool hasAlpha = container.HasAlpha;
        int channels = hasAlpha ? 4 : 3;
        AvifRgbOutput rgbOutput = wide ? AvifRgbOutput.Rgba16 : AvifRgbOutput.Rgba8;
        PixelFormat sourceRgba = wide ? PixelFormat.Rgba64 : PixelFormat.Rgba32;
        PixelFormat? convertTo = nativeFormat == sourceRgba ? null : nativeFormat;

        BoxDownscaler box = new(srcRect.Width, srcRect.Height, channels, wide ? SampleFormat.UInt16 : SampleFormat.UInt8, factor);
        int srcRowBytes = box.SourceRowBytes;
        int maxChunkRows = Math.Max(1, (4 << 20) / srcRowBytes);
        byte[]? chunk = null;

        using AvifGridRowWindow window = new(container, tileSize.Value, alphaTileSize, x0, x1, rgbOutput);
        int outRow = 0;
        for (int y = y0; y < y1;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int tileBottom = ((y / window.PrimaryTileHeight) + 1) * window.PrimaryTileHeight;
            int chunkRows = Math.Min(y1 - y, Math.Min(tileBottom - y, maxChunkRows));
            int batchEnd = y + chunkRows;

            (int minP, int maxP) = window.PrimaryRowRange(y, batchEnd);
            (int minA, int maxA) = window.AlphaRowRange(y, batchEnd);
            window.ReleaseBefore(minP, Math.Max(0, minA));

            for (int gy = minP; gy <= maxP; gy++)
            {
                if (window.IsPrimaryRowLoaded(gy))
                    continue;
                (byte[][] payloads, byte[][] configs) = ResolveGridRow(data, container.Items, plan, gy, window.PrimaryColStart, window.PrimaryColEnd);
                window.DecodePrimaryRow(gy, payloads, configs);
            }

            if (container.Alpha is { } alpha)
            {
                for (int agy = minA; agy <= maxA; agy++)
                {
                    if (window.IsAlphaRowLoaded(agy))
                        continue;
                    (byte[][] payloads, byte[][] configs) = ResolveGridRow(data, container.Items, alpha, agy, window.AlphaColStart, window.AlphaColEnd);
                    window.DecodeAlphaRow(agy, payloads, configs);
                }
            }

            int needBytes = chunkRows * srcRowBytes;
            if (chunk is null || chunk.Length < needBytes)
                chunk = new byte[needBytes];
            window.RenderRows(y, batchEnd, chunk.AsSpan(0, needBytes), srcRowBytes, convertTo);

            for (int r = 0; r < chunkRows; r++)
            {
                if (box.PushRow(chunk.AsSpan(r * srcRowBytes, srcRowBytes)))
                {
                    box.TakeRow(destination.Slice(outRow * dstStride, box.OutputRowBytes));
                    outRow++;
                }
            }
            y = batchEnd;
        }

        return true;
    }

    private static (byte[][] Payloads, byte[][] Configs) ResolveGridRow(ReadOnlySpan<byte> data, ItemContainer items,
        AvifContainer.ImagePlan plan, int gy, int colStart, int colEnd)
    {
        int count = colEnd - colStart + 1;
        byte[][] payloads = new byte[count][];
        byte[][] configs = new byte[count][];
        int rowBase = gy * plan.GridColumns;
        for (int k = 0; k < count; k++)
        {
            int idx = rowBase + colStart + k;
            payloads[k] = ResolveItemBytes(data, items, plan.Tiles[idx]);
            AvifContainer.Av1Config cfg = plan.TileConfigs[idx];
            configs[k] = cfg.ConfigObusLength > 0 ? data.Slice(cfg.ConfigObusOffset, cfg.ConfigObusLength).ToArray() : [];
        }
        return (payloads, configs);
    }
}
