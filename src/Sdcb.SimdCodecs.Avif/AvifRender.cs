using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif.Av1;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>What a render writes per pixel.</summary>
internal enum AvifRgbOutput
{
    /// <summary>RGBA8 from <see cref="AvifColor.For"/>.</summary>
    Rgba8,
    /// <summary>RGBA16 from <see cref="AvifColor.For16"/>.</summary>
    Rgba16,
    /// <summary>The high bytes of <see cref="Rgba16"/> (what converting RGBA16 to RGBA8 gives), as RGBA8.</summary>
    Rgba8High,
}

/// <summary>
/// The decoded samples of one image laid out on its canvas: a single picture, or a grid of cells of one size (each a
/// tile-sized picture at <c>(column · CellWidth, row · CellHeight)</c>). Cells may be absent (not decoded, or already
/// released): only the ones a render touches have to be there.
/// </summary>
internal sealed class AvifCanvas<T> where T : unmanaged
{
    private readonly T[]?[] _y, _cb, _cr;
    private readonly int[] _yStride, _cStride;

    internal AvifCanvas(int width, int height, int cellWidth, int cellHeight, int columns, int rows, int subX, int subY, bool monochrome)
    {
        Width = width;
        Height = height;
        CellWidth = cellWidth;
        CellHeight = cellHeight;
        Columns = columns;
        Rows = rows;
        SubX = monochrome ? 0 : subX;
        SubY = monochrome ? 0 : subY;
        Monochrome = monochrome;
        int count = columns * rows;
        _y = new T[count][];
        _cb = new T[count][];
        _cr = new T[count][];
        _yStride = new int[count];
        _cStride = new int[count];
    }

    /// <summary>The canvas size: chroma is interpolated inside it, and positions past its edge take the edge sample.</summary>
    internal int Width { get; }
    internal int Height { get; }
    internal int CellWidth { get; }
    internal int CellHeight { get; }
    internal int Columns { get; }
    internal int Rows { get; }
    internal int SubX { get; }
    internal int SubY { get; }
    internal bool Monochrome { get; }
    internal int ChromaWidth => (Width + SubX) >> SubX;
    internal int ChromaHeight => (Height + SubY) >> SubY;

    /// <summary>A single picture (or composed planes) covering the canvas.</summary>
    internal static AvifCanvas<T> Single(int width, int height, int pictureWidth, int pictureHeight, int subX, int subY, bool monochrome) =>
        new(width, height, pictureWidth, pictureHeight, 1, 1, subX, subY, monochrome);

    internal void SetCell(int index, Av1Picture pic)
    {
        T[][] planes = pic.PlanesOf<T>();
        SetCell(index, planes[0], pic.PlaneStrides[0],
            Monochrome ? null : planes[1], Monochrome ? null : planes[2], Monochrome ? 0 : pic.PlaneStrides[1]);
    }

    internal void SetCell(int index, T[] y, int yStride, T[]? cb, T[]? cr, int cStride)
    {
        _y[index] = y;
        _yStride[index] = yStride;
        _cb[index] = cb;
        _cr[index] = cr;
        _cStride[index] = cStride;
    }

    internal void ClearCell(int index)
    {
        _y[index] = null;
        _cb[index] = null;
        _cr[index] = null;
    }

    /// <summary>
    /// Samples [<paramref name="x0"/>, <paramref name="x0"/> + <paramref name="count"/>) of row <paramref name="row"/>
    /// of plane <paramref name="plane"/> (0 = Y, 1 = Cb, 2 = Cr; plane coordinates, all inside the canvas): the cell's
    /// own row when one cell holds them all, else gathered into <paramref name="scratch"/>.
    /// </summary>
    internal ReadOnlySpan<T> Row(int plane, int row, int x0, int count, Span<T> scratch)
    {
        int sx = plane == 0 ? 0 : SubX, sy = plane == 0 ? 0 : SubY;
        int cellW = (CellWidth + sx) >> sx, cellH = (CellHeight + sy) >> sy;
        int gridRow = Math.Min(row / cellH, Rows - 1);
        int r = row - gridRow * cellH;
        int gridCol = Math.Min(x0 / cellW, Columns - 1);
        int c = x0 - gridCol * cellW;
        if (c + count <= cellW || Columns == 1)
            return CellRow(plane, gridRow * Columns + gridCol, r, c, count);

        int done = 0;
        while (done < count)
        {
            int run = Math.Min(count - done, cellW - c);
            CellRow(plane, gridRow * Columns + gridCol, r, c, run).CopyTo(scratch[done..]);
            done += run;
            gridCol++;
            c = 0;
        }
        return scratch[..count];
    }

    /// <summary>
    /// Chroma samples of columns [<paramref name="cx0"/>, <paramref name="cx0"/> + <paramref name="count"/>) of chroma
    /// row <paramref name="row"/> (inside the plane) into <paramref name="dst"/>, columns outside the canvas's chroma
    /// width taking its edge sample.
    /// </summary>
    internal void ClampedChromaRow(int plane, int row, int cx0, int count, Span<T> dst)
    {
        int width = ChromaWidth;
        int from = Math.Max(cx0, 0), to = Math.Min(cx0 + count, width);
        if (from >= to)
        {
            // Every column is past one edge: the whole row is that edge's sample.
            T edge = Row(plane, row, cx0 < 0 ? 0 : width - 1, 1, dst)[0];
            dst[..count].Fill(edge);
            return;
        }
        int lead = from - cx0;
        Row(plane, row, from, to - from, dst[lead..]).CopyTo(dst[lead..]);
        dst[..lead].Fill(dst[lead]);
        dst[(to - cx0)..count].Fill(dst[to - cx0 - 1]);
    }

    private ReadOnlySpan<T> CellRow(int plane, int cell, int row, int x, int count)
    {
        T[] buf = (plane switch { 0 => _y[cell], 1 => _cb[cell], _ => _cr[cell] })
            ?? throw new InvalidOperationException($"AVIF grid cell {cell} is not decoded.");
        int stride = plane == 0 ? _yStride[cell] : _cStride[cell];
        return buf.AsSpan(row * stride + x, count);
    }
}

/// <summary>
/// Where a render puts canvas pixel (x, y): at output (A·x + B·y + C, D·x + E·y + F) of an output of
/// <c>OutWidth × OutHeight</c> pixels, dropping what falls outside it. The 2 × 2 part is a rotation / mirror (entries
/// −1, 0 or 1), as <c>clap</c> / <c>irot</c> / <c>imir</c> compose to; a region is one more translation.
/// </summary>
internal readonly record struct AvifPlacement(int A, int B, int C, int D, int E, int F, int OutWidth, int OutHeight)
{
    internal static AvifPlacement Identity(int width, int height) => new(1, 0, 0, 0, 1, 0, width, height);

    internal bool KeepsRows => A == 1 && B == 0 && D == 0 && E == 1;

    /// <summary>This placement with the output cut to <paramref name="region"/> (output coordinates).</summary>
    internal AvifPlacement Cut(PixelRect region) =>
        this with { C = C - region.X, F = F - region.Y, OutWidth = region.Width, OutHeight = region.Height };

    /// <summary>The canvas rectangle [X0, X1) × [Y0, Y1) whose pixels land in the output, clipped to the canvas.</summary>
    internal (int X0, int Y0, int X1, int Y1) Preimage(int canvasWidth, int canvasHeight)
    {
        // The 2 × 2 part is orthogonal, so its inverse is its transpose.
        int ax = -C, ay = -F, bx = OutWidth - 1 - C, by = OutHeight - 1 - F;
        int xa = A * ax + D * ay, ya = B * ax + E * ay;
        int xb = A * bx + D * by, yb = B * bx + E * by;
        int x0 = Math.Max(Math.Min(xa, xb), 0), x1 = Math.Min(Math.Max(xa, xb) + 1, canvasWidth);
        int y0 = Math.Max(Math.Min(ya, yb), 0), y1 = Math.Min(Math.Max(ya, yb) + 1, canvasHeight);
        return x0 < x1 && y0 < y1 ? (x0, y0, x1, y1) : (0, 0, 0, 0);
    }
}

/// <summary>Per-image colour conversion settings of a render.</summary>
internal readonly record struct AvifColorSetup(
    int BitDepth, int MatrixCoefficients, bool FullRange, int ColourPrimaries, int ChromaSamplePosition,
    bool Premultiplied, int AlphaBitDepth, bool AlphaFullRange);

/// <summary>
/// Renders canvas pixels to RGBA row by row: each row's luma, its chroma interpolated at the luma positions
/// (<see cref="AvifChroma"/>), alpha, then the row kernels of <see cref="AvifColor"/> (or the per-pixel formula for
/// premultiplied alpha and the matrices the kernels do not cover). Rows are independent, so any rectangle renders
/// the pixels the whole canvas would.
/// </summary>
internal sealed class AvifRenderer<TC, TA> where TC : unmanaged where TA : unmanaged
{
    private readonly AvifCanvas<TC> _color;
    private readonly AvifCanvas<TA>? _alpha;
    private readonly AvifColorSetup _setup;
    private readonly AvifRgbOutput _output;
    private readonly AvifColor.Coefficients _k8;
    private readonly AvifColor.Coefficients16 _k16;
    private readonly AvifChroma.Siting _siting;
    private readonly bool _rowKernels;

    internal AvifRenderer(AvifCanvas<TC> color, AvifCanvas<TA>? alpha, in AvifColorSetup setup, AvifRgbOutput output)
    {
        _color = color;
        _alpha = alpha;
        _setup = setup;
        _output = output;
        // Grey is luma alone, whatever the matrix: a monochrome picture converts as YCbCr (2 = unspecified) does.
        int matrix = color.Monochrome ? 2 : setup.MatrixCoefficients;
        if (output == AvifRgbOutput.Rgba8)
            _k8 = AvifColor.For(matrix, setup.FullRange, setup.BitDepth, setup.ColourPrimaries);
        else
            _k16 = AvifColor.For16(matrix, setup.FullRange, setup.BitDepth, setup.ColourPrimaries);
        _rowKernels = (output == AvifRgbOutput.Rgba8 ? _k8.RowKernels : _k16.RowKernels) && !setup.Premultiplied;
        _siting = AvifChroma.Siting.Of(color.SubX, color.SubY, setup.ChromaSamplePosition);
    }

    internal int BytesPerPixel => _output == AvifRgbOutput.Rgba16 ? 8 : 4;

    /// <summary>Per-thread row buffers for rows of up to <c>width</c> pixels.</summary>
    internal sealed class Scratch(int width, int bytesPerPixel)
    {
        internal readonly TC[] Luma = new TC[width];
        internal readonly TC[] ChromaA = new TC[(width >> 1) + 4];
        internal readonly TC[] ChromaB = new TC[(width >> 1) + 4];
        internal readonly TC[] Cb = new TC[width + 1];
        internal readonly TC[] Cr = new TC[width + 1];
        internal readonly TA[] Alpha = new TA[width];
        internal readonly byte[] Rgba = new byte[width * bytesPerPixel];
    }

    internal Scratch NewScratch(int width) => new(width, BytesPerPixel);

    /// <summary>Canvas row <paramref name="y"/>, pixels [<paramref name="x0"/>, + <paramref name="count"/>), into <paramref name="rgba"/>.</summary>
    internal void RenderRow(int y, int x0, int count, Scratch s, Span<byte> rgba)
    {
        var color = _color;
        bool mono = color.Monochrome;
        ReadOnlySpan<TC> luma = color.Row(0, y, x0, count, s.Luma);
        ReadOnlySpan<TC> cb = default, cr = default;
        if (!mono)
        {
            if (color.SubX == 0 && color.SubY == 0)
            {
                cb = color.Row(1, y, x0, count, s.Cb);
                cr = color.Row(2, y, x0, count, s.Cr);
            }
            else
            {
                int xe = x0 & ~1, ne = count + (x0 - xe);
                int cx0 = (xe >> color.SubX) - 1, cn = (ne >> 1) + 2;
                var (rowA, wa, rowB, wb) = AvifChroma.Rows(y, color.SubY, _siting.CositedY, color.ChromaHeight);
                cb = Upsample(1, rowA, wa, rowB, wb, cx0, cn, ne, s, s.Cb).Slice(x0 - xe, count);
                cr = Upsample(2, rowA, wa, rowB, wb, cx0, cn, ne, s, s.Cr).Slice(x0 - xe, count);
            }
        }
        ReadOnlySpan<TA> alpha = _alpha is null ? default : _alpha.Row(0, y, x0, count, s.Alpha);

        if (_rowKernels)
        {
            switch (_output)
            {
                case AvifRgbOutput.Rgba8:
                    AvifColor.RowToRgba8(luma, cb, cr, mono, 0, in _k8, rgba);
                    break;
                case AvifRgbOutput.Rgba16:
                    AvifColor.RowToRgba16(luma, cb, cr, mono, 0, in _k16, MemoryMarshal.Cast<byte, ushort>(rgba));
                    break;
                default:
                    AvifColor.RowToRgba8Wide(luma, cb, cr, mono, 0, in _k16, rgba);
                    break;
            }
            if (_alpha is not null)
                WriteAlpha(alpha, rgba);
            return;
        }

        int aBd = _setup.AlphaBitDepth;
        bool aFull = _setup.AlphaFullRange, prem = _setup.Premultiplied, hasAlpha = _alpha is not null;
        if (_output == AvifRgbOutput.Rgba8)
        {
            for (int x = 0; x < count; x++)
            {
                byte a = hasAlpha ? AvifColor.SampleAlphaTo8((ushort)Px.Get(alpha[x]), aBd, aFull) : (byte)255;
                AvifColor.PixelToRgba((ushort)Px.Get(luma[x]), mono ? (ushort)0 : (ushort)Px.Get(cb[x]), mono ? (ushort)0 : (ushort)Px.Get(cr[x]),
                    mono, in _k8, a, prem, out rgba[x * 4], out rgba[x * 4 + 1], out rgba[x * 4 + 2], out rgba[x * 4 + 3]);
            }
            return;
        }
        Span<ushort> rgba16 = _output == AvifRgbOutput.Rgba16 ? MemoryMarshal.Cast<byte, ushort>(rgba) : default;
        for (int x = 0; x < count; x++)
        {
            ushort a = hasAlpha ? AvifColor.SampleAlphaTo16((ushort)Px.Get(alpha[x]), aBd, aFull) : (ushort)65535;
            AvifColor.PixelToRgba16((ushort)Px.Get(luma[x]), mono ? (ushort)0 : (ushort)Px.Get(cb[x]), mono ? (ushort)0 : (ushort)Px.Get(cr[x]),
                mono, in _k16, a, prem, out ushort r, out ushort g, out ushort b, out ushort ao);
            if (_output == AvifRgbOutput.Rgba16)
            {
                rgba16[x * 4] = r;
                rgba16[x * 4 + 1] = g;
                rgba16[x * 4 + 2] = b;
                rgba16[x * 4 + 3] = ao;
            }
            else
            {
                rgba[x * 4] = (byte)(r >> 8);
                rgba[x * 4 + 1] = (byte)(g >> 8);
                rgba[x * 4 + 2] = (byte)(b >> 8);
                rgba[x * 4 + 3] = (byte)(ao >> 8);
            }
        }
    }

    private Span<TC> Upsample(int plane, int rowA, int wa, int rowB, int wb, int cx0, int cn, int ne, Scratch s, TC[] dst)
    {
        _color.ClampedChromaRow(plane, rowA, cx0, cn, s.ChromaA);
        if (wb != 0)
            _color.ClampedChromaRow(plane, rowB, cx0, cn, s.ChromaB);
        ReadOnlySpan<TC> a = s.ChromaA.AsSpan(0, cn);
        ReadOnlySpan<TC> b = wb != 0 ? s.ChromaB.AsSpan(0, cn) : a;
        AvifChroma.UpsampleRow(a, b, wa, wb, _siting.CositedX, dst.AsSpan(0, ne));
        return dst.AsSpan(0, ne);
    }

    private void WriteAlpha(ReadOnlySpan<TA> alpha, Span<byte> rgba)
    {
        int aBd = _setup.AlphaBitDepth;
        bool aFull = _setup.AlphaFullRange;
        switch (_output)
        {
            case AvifRgbOutput.Rgba8:
                for (int x = 0; x < alpha.Length; x++)
                    rgba[x * 4 + 3] = AvifColor.SampleAlphaTo8((ushort)Px.Get(alpha[x]), aBd, aFull);
                break;
            case AvifRgbOutput.Rgba16:
                var rgba16 = MemoryMarshal.Cast<byte, ushort>(rgba);
                for (int x = 0; x < alpha.Length; x++)
                    rgba16[x * 4 + 3] = AvifColor.SampleAlphaTo16((ushort)Px.Get(alpha[x]), aBd, aFull);
                break;
            default:
                for (int x = 0; x < alpha.Length; x++)
                    rgba[x * 4 + 3] = (byte)(AvifColor.SampleAlphaTo16((ushort)Px.Get(alpha[x]), aBd, aFull) >> 8);
                break;
        }
    }

    /// <summary>
    /// Renders canvas rows [<paramref name="y0"/>, <paramref name="y1"/>) × columns [<paramref name="x0"/>,
    /// <paramref name="x1"/>) into <paramref name="destination"/> (output rows <paramref name="stride"/> bytes apart)
    /// through <paramref name="placement"/>. With <paramref name="convertTo"/> (rows kept in place only), each row is
    /// converted from RGBA8 / RGBA16 to that format on the way.
    /// </summary>
    internal unsafe void Render(int x0, int y0, int x1, int y1, in AvifPlacement placement, Span<byte> destination, int stride,
        bool parallel, PixelFormat? convertTo = null)
    {
        if (x0 >= x1 || y0 >= y1)
            return;
        if (convertTo is not null && !placement.KeepsRows)
            throw new InvalidOperationException("Converting rows needs a placement that keeps them.");
        int width = x1 - x0;
        int bpp = BytesPerPixel;
        var p = placement;
        fixed (byte* dstBase = destination)
        {
            nint dstPtr = (nint)dstBase;
            int dstLen = destination.Length;
            void Row(int y, Scratch s)
            {
                var dst = new Span<byte>((byte*)dstPtr, dstLen);
                if (p.KeepsRows)
                {
                    int oy = y + p.F, ox = x0 + p.C;
                    if (convertTo is { } format)
                    {
                        Span<byte> rgba = s.Rgba.AsSpan(0, width * bpp);
                        RenderRow(y, x0, width, s, rgba);
                        var source = _output == AvifRgbOutput.Rgba16 ? PixelFormat.Rgba64 : PixelFormat.Rgba32;
                        int outBpp = format.BytesPerPixel;
                        PixelConverter.Convert(rgba, width * bpp, source, dst.Slice(oy * stride + ox * outBpp, width * outBpp),
                            width * outBpp, format, width, 1);
                    }
                    else
                    {
                        RenderRow(y, x0, width, s, dst.Slice(oy * stride + ox * bpp, width * bpp));
                    }
                    return;
                }
                Span<byte> row = s.Rgba.AsSpan(0, width * bpp);
                RenderRow(y, x0, width, s, row);
                for (int i = 0; i < width; i++)
                {
                    int x = x0 + i;
                    int ox = p.A * x + p.B * y + p.C, oy = p.D * x + p.E * y + p.F;
                    if ((uint)ox >= (uint)p.OutWidth || (uint)oy >= (uint)p.OutHeight)
                        continue;
                    row.Slice(i * bpp, bpp).CopyTo(dst.Slice(oy * stride + ox * bpp, bpp));
                }
            }

            if (parallel && y1 - y0 > 1)
            {
                Parallel.For(y0, y1, AvifDiagnostics.ParallelOptions, () => NewScratch(width), (y, _, s) =>
                {
                    Row(y, s);
                    return s;
                }, _ => { });
            }
            else
            {
                var s = NewScratch(width);
                for (int y = y0; y < y1; y++)
                    Row(y, s);
            }
        }
    }
}
