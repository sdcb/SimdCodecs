using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Sdcb.SimdCodecs.Avif;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The layer above the AV1 decoder reads planes of either sample type (byte for 8-bit pictures, ushort for deeper
/// ones): the colour-conversion kernels, the RGBA row renderers and the plane copies must give from a byte row
/// exactly what they give from a ushort row holding the same 8-bit values, on every tier (vector against scalar).
/// </summary>
public sealed class AvifPixelOutputTests
{
    private static readonly int[] Widths = [1, 7, 8, 15, 16, 17, 31, 33, 64, 101];

    public static TheoryData<bool, int> Cases()
    {
        var data = new TheoryData<bool, int>();
        foreach (bool full in new[] { false, true })
            foreach (int matrix in new[] { 0, 1, 2, 4, 6, 7, 9 })
                data.Add(full, matrix);
        return data;
    }

    private static (byte[] Bytes, ushort[] Words) Samples(Random rng, int n, int max = 255)
    {
        var b = new byte[n];
        var w = new ushort[n];
        for (int i = 0; i < n; i++)
        {
            int v = rng.Next(max + 1);
            b[i] = (byte)Math.Min(v, 255);
            w[i] = (ushort)v;
        }
        return (b, w);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void RowKernels_ByteRowsEqualUshortRows(bool fullRange, int matrix)
    {
        var rng = new Random(matrix * 10 + (fullRange ? 1 : 0));
        var k8 = AvifColor.For(matrix, fullRange, 8);
        var k16 = AvifColor.For16(matrix, fullRange, 8);
        foreach (int width in Widths)
        {
            foreach (bool mono in new[] { false, true })
            {
                foreach (int subX in new[] { 0, 1 })
                {
                    int cw = (width + subX) >> subX;
                    var (yb, yw) = Samples(rng, width);
                    var (cbb, cbw) = Samples(rng, cw);
                    var (crb, crw) = Samples(rng, cw);
                    string what = $"full={fullRange} mc={matrix} w={width} mono={mono} subX={subX}";

                    if (!k8.Identity)
                    {
                        var expected = new byte[width * 4];
                        AvifColor.RowToRgba8Scalar<ushort>(yw, cbw, crw, mono, subX, in k8, expected, 0);
                        var scalar = new byte[width * 4];
                        AvifColor.RowToRgba8Scalar<byte>(yb, cbb, crb, mono, subX, in k8, scalar, 0);
                        scalar.ShouldBe(expected, what);
                        var dispatched = new byte[width * 4];
                        AvifColor.RowToRgba8<byte>(yb, cbb, crb, mono, subX, in k8, dispatched);
                        dispatched.ShouldBe(expected, what);
                        if (Vector128.IsHardwareAccelerated)
                        {
                            var vector = new byte[width * 4];
                            int done = AvifColor.RowToRgba8Vector<byte>(yb, cbb, crb, mono, subX, in k8, vector);
                            AvifColor.RowToRgba8Scalar<byte>(yb, cbb, crb, mono, subX, in k8, vector, done);
                            vector.ShouldBe(expected, what);
                            if (width >= 16)
                                done.ShouldBeGreaterThan(0, what);
                        }
                    }

                    if (!k16.Identity)
                    {
                        var expected16 = new ushort[width * 4];
                        AvifColor.RowToRgba16Scalar<ushort>(yw, cbw, crw, mono, subX, in k16, expected16, 0);
                        var got16 = new ushort[width * 4];
                        AvifColor.RowToRgba16<byte>(yb, cbb, crb, mono, subX, in k16, got16);
                        got16.ShouldBe(expected16, what);

                        var expectedWide = new byte[width * 4];
                        AvifColor.RowToRgba8WideScalar<ushort>(yw, cbw, crw, mono, subX, in k16, expectedWide, 0);
                        var gotWide = new byte[width * 4];
                        AvifColor.RowToRgba8Wide<byte>(yb, cbb, crb, mono, subX, in k16, gotWide);
                        gotWide.ShouldBe(expectedWide, what);
                        if (Vector128.IsHardwareAccelerated)
                        {
                            var v16 = new ushort[width * 4];
                            int d16 = AvifColor.RowToRgba16Vector<byte>(yb, cbb, crb, mono, subX, in k16, v16);
                            AvifColor.RowToRgba16Scalar<byte>(yb, cbb, crb, mono, subX, in k16, v16, d16);
                            v16.ShouldBe(expected16, what);
                            var vWide = new byte[width * 4];
                            int dWide = AvifColor.RowToRgba8WideVector<byte>(yb, cbb, crb, mono, subX, in k16, vWide);
                            AvifColor.RowToRgba8WideScalar<byte>(yb, cbb, crb, mono, subX, in k16, vWide, dWide);
                            vWide.ShouldBe(expectedWide, what);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The renderer's RGBA8 / RGBA16 / RGBA16-high-byte outputs over every combination of colour and alpha sample type, straight and
    /// premultiplied, with and without alpha, in studio and full range: a byte plane renders as the ushort plane of
    /// the same values. A ushort alpha plane may be deeper than the colour (an 8-bit colour picture with 10-bit alpha).
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void RowRenderers_ByteAndMixedPlanesEqualUshortPlanes(bool fullRange, int matrix)
    {
        var rng = new Random(1000 + matrix * 10 + (fullRange ? 1 : 0));
        const int Rows = 4;
        foreach (int width in Widths)
        {
            foreach (bool mono in new[] { false, true })
            {
                foreach (var (subX, subY) in new[] { (0, 0), (1, 0), (1, 1) })
                {
                    int cw = (width + subX) >> subX, ch = (Rows + subY) >> subY;
                    int yStride = width + 3, cStride = cw + 5, aStride = width + 1;
                    var (yb, yw) = Samples(rng, yStride * Rows);
                    var (cbb, cbw) = Samples(rng, cStride * ch);
                    var (crb, crw) = Samples(rng, cStride * ch);
                    var (ab, aw) = Samples(rng, aStride * Rows);
                    var (_, aw10) = Samples(rng, aStride * Rows, 1023);

                    foreach (bool prem in new[] { false, true })
                    {
                        foreach (int alphaKind in new[] { 0, 8, 10 }) // none, 8-bit, 10-bit (ushort only)
                        {
                            foreach (bool aFull in new[] { true, false })
                            {
                                string what = $"full={fullRange} mc={matrix} w={width} mono={mono} sub={subX}{subY} prem={prem} alpha={alphaKind} aFull={aFull}";
                                int aBd = alphaKind == 10 ? 10 : 8;
                                ushort[]? aRef = alphaKind switch { 0 => null, 8 => aw, _ => aw10 };
                                byte[]? aByte = alphaKind == 8 ? ab : null;

                                var setup = new AvifColorSetup(8, matrix, fullRange, 2, 0, prem, aBd, aFull);
                                foreach (var output in new[] { AvifRgbOutput.Rgba8, AvifRgbOutput.Rgba16, AvifRgbOutput.Rgba8High })
                                {
                                    string w2 = $"{what} out={output}";
                                    byte[] expected = RenderRect<ushort, ushort>(yw, mono ? null : cbw, mono ? null : crw, aRef,
                                        width, Rows, yStride, cStride, aStride, mono, subX, subY, setup, output);
                                    RenderRect<byte, ushort>(yb, mono ? null : cbb, mono ? null : crb, aRef,
                                        width, Rows, yStride, cStride, aStride, mono, subX, subY, setup, output).ShouldBe(expected, w2);
                                    if (alphaKind != 10) // a byte alpha plane is never deeper than 8 bits
                                    {
                                        RenderRect<byte, byte>(yb, mono ? null : cbb, mono ? null : crb, aByte,
                                            width, Rows, yStride, cStride, aStride, mono, subX, subY, setup, output).ShouldBe(expected, w2);
                                        RenderRect<ushort, byte>(yw, mono ? null : cbw, mono ? null : crw, aByte,
                                            width, Rows, yStride, cStride, aStride, mono, subX, subY, setup, output).ShouldBe(expected, w2);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The chroma upsampling kernel: the vector form plus its scalar tail writes what the scalar form writes alone,
    /// for byte and ushort samples up to 12 bits, both sitings and every vertical weight pair.
    /// </summary>
    [Fact]
    public void ChromaUpsampling_VectorEqualsScalar()
    {
        var rng = new Random(77);
        foreach (int width in Widths.Concat([2, 3, 18, 200]))
        {
            int n = (width >> 1) + 2;
            foreach (bool cosited in new[] { false, true })
            {
                foreach (var (wa, wb) in new[] { (4, 0), (3, 1), (1, 3), (2, 2) })
                {
                    string what = $"w={width} cosited={cosited} weights={wa},{wb}";
                    var (_, aw) = Samples(rng, n, 4095);
                    var (_, bw) = Samples(rng, n, 4095);
                    var (ab, _) = Samples(rng, n);
                    var (bb, _) = Samples(rng, n);
                    var expectedW = new ushort[width];
                    AvifChroma.UpsampleRowScalar<ushort>(aw, bw, wa, wb, cosited, expectedW, 0);
                    var gotW = new ushort[width];
                    AvifChroma.UpsampleRow<ushort>(aw, bw, wa, wb, cosited, gotW);
                    gotW.ShouldBe(expectedW, what);
                    var expectedB = new byte[width];
                    AvifChroma.UpsampleRowScalar<byte>(ab, bb, wa, wb, cosited, expectedB, 0);
                    var gotB = new byte[width];
                    AvifChroma.UpsampleRow<byte>(ab, bb, wa, wb, cosited, gotB);
                    gotB.ShouldBe(expectedB, what);
                    if (Vector128.IsHardwareAccelerated)
                    {
                        var v = new ushort[width];
                        int done = AvifChroma.UpsampleRowVector<ushort>(aw, bw, wa, wb, cosited, v);
                        AvifChroma.UpsampleRowScalar<ushort>(aw, bw, wa, wb, cosited, v, done);
                        v.ShouldBe(expectedW, what);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A grid renders as the canvas its cells compose to, also near the cells' edges where chroma interpolates
    /// across them, and every rectangle of it renders those pixels of the whole (what region decoding relies on).
    /// </summary>
    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(1, 1, 2)]
    [InlineData(1, 0, 0)]
    [InlineData(0, 0, 0)]
    public void GridCells_RenderAsTheComposedCanvas(int subX, int subY, int csp)
    {
        var rng = new Random(subX * 100 + subY * 10 + csp);
        const int CellW = 10, CellH = 6, Cols = 3, Rows = 3, W = 27, H = 17; // the last column and row are cut
        int ccw = CellW >> subX, cch = CellH >> subY;
        var (_, y) = Samples(rng, Cols * CellW * Rows * CellH, 1023);
        var (_, cb) = Samples(rng, Cols * ccw * Rows * cch, 1023);
        var (_, cr) = Samples(rng, Cols * ccw * Rows * cch, 1023);
        int yStride = Cols * CellW, cStride = Cols * ccw;
        var setup = new AvifColorSetup(10, 1, false, 1, csp, false, 8, true);

        var whole = AvifCanvas<ushort>.Single(W, H, yStride, Rows * CellH, subX, subY, monochrome: false);
        whole.SetCell(0, y, yStride, cb, cr, cStride);
        var grid = new AvifCanvas<ushort>(W, H, CellW, CellH, Cols, Rows, subX, subY, monochrome: false);
        for (int i = 0; i < Cols * Rows; i++)
        {
            int gx = i % Cols, gy = i / Cols;
            grid.SetCell(i, Cut(y, yStride, gx * CellW, gy * CellH, CellW, CellH), CellW,
                Cut(cb, cStride, gx * ccw, gy * cch, ccw, cch), Cut(cr, cStride, gx * ccw, gy * cch, ccw, cch), ccw);
        }

        foreach (var output in new[] { AvifRgbOutput.Rgba8, AvifRgbOutput.Rgba16 })
        {
            var expected = RenderCanvas(whole, setup, output, 0, 0, W, H);
            RenderCanvas(grid, setup, output, 0, 0, W, H).ShouldBe(expected, $"{output} whole grid");
            int bpp = output == AvifRgbOutput.Rgba16 ? 8 : 4;
            foreach (var (x0, y0, x1, y1) in new[] { (0, 0, 1, 1), (9, 5, 11, 7), (10, 6, 20, 12), (3, 2, 26, 16), (19, 11, 27, 17), (1, 0, 2, 17) })
            {
                var part = RenderCanvas(grid, setup, output, x0, y0, x1, y1);
                for (int row = y0; row < y1; row++)
                    part.AsSpan((row - y0) * (x1 - x0) * bpp, (x1 - x0) * bpp).ToArray()
                        .ShouldBe(expected.AsSpan((row * W + x0) * bpp, (x1 - x0) * bpp).ToArray(), $"{output} ({x0},{y0})-({x1},{y1}) row {row}");
            }
        }

        static ushort[] Cut(ushort[] plane, int stride, int x0, int y0, int w, int h)
        {
            var cell = new ushort[w * h];
            for (int r = 0; r < h; r++)
                plane.AsSpan((y0 + r) * stride + x0, w).CopyTo(cell.AsSpan(r * w));
            return cell;
        }
    }

    private static byte[] RenderCanvas(AvifCanvas<ushort> canvas, AvifColorSetup setup, AvifRgbOutput output, int x0, int y0, int x1, int y1)
    {
        var renderer = new AvifRenderer<ushort, ushort>(canvas, null, setup, output);
        int w = x1 - x0, bpp = renderer.BytesPerPixel;
        var dst = new byte[w * (y1 - y0) * bpp];
        var placement = AvifPlacement.Identity(canvas.Width, canvas.Height).Cut(new Abstractions.PixelRect(x0, y0, w, y1 - y0));
        renderer.Render(x0, y0, x1, y1, placement, dst, w * bpp, parallel: false);
        return dst;
    }

    /// <summary>
    /// YCgCo-R (matrix_coefficients 16 and 17) is lossless: RGB through H.273's forward equations (Co = R − B,
    /// t = B + (Co ≫ 1), Cg = G − t, Y = t + (Cg ≫ 1)) decodes back exactly, at the RGB depth the matrix implies.
    /// </summary>
    [Theory]
    [InlineData(16, 10)]
    [InlineData(17, 9)]
    [InlineData(16, 12)]
    public void YCgCoR_RoundTripsExactly(int mc, int bitDepth)
    {
        int rgbDepth = bitDepth - (mc == 16 ? 2 : 1), rgbMax = (1 << rgbDepth) - 1, off = 1 << (bitDepth - 1);
        var rng = new Random(mc * 100 + bitDepth);
        const int W = 33, H = 3;
        var rgb = new int[W * H * 3];
        var y = new ushort[W * H];
        var cb = new ushort[W * H];
        var cr = new ushort[W * H];
        for (int i = 0; i < W * H; i++)
        {
            int r = rng.Next(rgbMax + 1), g = rng.Next(rgbMax + 1), b = rng.Next(rgbMax + 1);
            if (i < 8) (r, g, b) = ((i & 1) * rgbMax, ((i >> 1) & 1) * rgbMax, ((i >> 2) & 1) * rgbMax); // the corners
            (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) = (r, g, b);
            int co = r - b, t = b + (co >> 1), cg = g - t;
            y[i] = (ushort)(t + (cg >> 1));
            cb[i] = (ushort)(cg + off);
            cr[i] = (ushort)(co + off);
        }
        var setup = new AvifColorSetup(bitDepth, mc, true, 1, 0, false, 8, true);
        var rgba16 = MemoryMarshal.Cast<byte, ushort>(RenderRect<ushort, ushort>(y, cb, cr, null, W, H, W, W, W, false, 0, 0, setup, AvifRgbOutput.Rgba16));
        for (int i = 0; i < W * H; i++)
        {
            for (int c = 0; c < 3; c++)
            {
                // Full range scales the RGB depth's codes to 16 bits: v · 65535 / rgbMax, rounded.
                int expected = (int)Math.Round(rgb[i * 3 + c] * 65535.0 / rgbMax);
                ((int)rgba16[i * 4 + c]).ShouldBe(expected, $"mc={mc} bd={bitDepth} pixel {i} channel {c}");
            }
        }
    }

    /// <summary>Renders a single-picture canvas (planes at the given strides) whole.</summary>
    internal static byte[] RenderRect<TC, TA>(TC[] y, TC[]? cb, TC[]? cr, TA[]? a, int width, int rows, int yStride, int cStride,
        int aStride, bool mono, int subX, int subY, AvifColorSetup setup, AvifRgbOutput output)
        where TC : unmanaged where TA : unmanaged
    {
        var color = AvifCanvas<TC>.Single(width, rows, width, rows, subX, subY, mono);
        color.SetCell(0, y, yStride, cb, cr, cStride);
        AvifCanvas<TA>? alpha = null;
        if (a is not null)
        {
            alpha = AvifCanvas<TA>.Single(width, rows, width, rows, 0, 0, monochrome: true);
            alpha.SetCell(0, a, aStride, null, null, 0);
        }
        var renderer = new AvifRenderer<TC, TA>(color, alpha, setup, output);
        var dst = new byte[width * rows * renderer.BytesPerPixel];
        renderer.Render(0, 0, width, rows, AvifPlacement.Identity(width, rows), dst, width * renderer.BytesPerPixel, parallel: false);
        return dst;
    }

    /// <summary>Plane output (and grid assembly) widen byte samples into the public ushort planes.</summary>
    [Fact]
    public void PlaneCopies_WidenBytesExactly()
    {
        var rng = new Random(7);
        foreach (int width in Widths)
        {
            const int Rows = 5;
            int srcStride = width + 9, dstStride = width * 2 + 3, dstOffset = 2 * dstStride + width / 2;
            var (sb, sw) = Samples(rng, srcStride * Rows);
            var expected = new ushort[dstOffset + Rows * dstStride];
            var got = new ushort[expected.Length];
            AvifDecoder.CopyPlaneRows<ushort>(sw, srcStride, width, Rows, expected, dstOffset, dstStride);
            AvifDecoder.CopyPlaneRows<byte>(sb, srcStride, width, Rows, got, dstOffset, dstStride);
            got.ShouldBe(expected, $"w={width}");

            // Untouched samples stay zero: nothing is written past a row's width.
            for (int y = 0; y < Rows; y++)
                for (int x = 0; x < width; x++)
                    expected[dstOffset + y * dstStride + x].ShouldBe(sw[y * srcStride + x]);
            expected.Count(v => v != 0).ShouldBeLessThanOrEqualTo(width * Rows);

            // Vector twin against the scalar.
            var row = sb.AsSpan(0, Math.Min(sb.Length, width * 3)).ToArray();
            var scalar = new ushort[row.Length];
            AvifColor.WidenBytesScalar(row, scalar, 0);
            var vector = new ushort[row.Length];
            int done = Vector128.IsHardwareAccelerated ? AvifColor.WidenBytesVector(row, vector) : 0;
            AvifColor.WidenBytesScalar(row, vector, done);
            vector.ShouldBe(scalar, $"w={width}");
            for (int i = 0; i < row.Length; i++)
                scalar[i].ShouldBe(row[i]);
        }
    }
}
