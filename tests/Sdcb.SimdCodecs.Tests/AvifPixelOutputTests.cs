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
    /// The RGBA8 / RGBA16 row renderers over every combination of colour and alpha sample type, straight and
    /// premultiplied, with and without alpha, in studio and full range: a byte plane renders as the ushort plane of
    /// the same values. A ushort alpha plane may be deeper than the colour (an 8-bit colour picture with 10-bit alpha).
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void RowRenderers_ByteAndMixedPlanesEqualUshortPlanes(bool fullRange, int matrix)
    {
        var rng = new Random(1000 + matrix * 10 + (fullRange ? 1 : 0));
        var k8 = AvifColor.For(matrix, fullRange, 8);
        var k16 = AvifColor.For16(matrix, fullRange, 8);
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

                                for (int y = 0; y < Rows; y++)
                                {
                                    var expected = new byte[width * 4];
                                    AvifDecoder.RenderRowRgba8<ushort, ushort>(yw, yStride, mono ? null : cbw, mono ? null : crw, cStride,
                                        aRef, aStride, aBd, aFull, mono, subX, subY, in k8, prem, expected, width, 0, -y, width, y);

                                    var bb = new byte[width * 4];
                                    AvifDecoder.RenderRowRgba8<byte, byte>(yb, yStride, mono ? null : cbb, mono ? null : crb, cStride,
                                        alphaKind == 10 ? null : aByte, aStride, aBd, aFull, mono, subX, subY, in k8, prem, bb, width, 0, -y, width, y);
                                    var bw = new byte[width * 4];
                                    AvifDecoder.RenderRowRgba8<byte, ushort>(yb, yStride, mono ? null : cbb, mono ? null : crb, cStride,
                                        aRef, aStride, aBd, aFull, mono, subX, subY, in k8, prem, bw, width, 0, -y, width, y);
                                    var wb = new byte[width * 4];
                                    AvifDecoder.RenderRowRgba8<ushort, byte>(yw, yStride, mono ? null : cbw, mono ? null : crw, cStride,
                                        alphaKind == 10 ? null : aByte, aStride, aBd, aFull, mono, subX, subY, in k8, prem, wb, width, 0, -y, width, y);

                                    bw.ShouldBe(expected, what);
                                    if (alphaKind != 10) // a byte alpha plane is never deeper than 8 bits
                                    {
                                        bb.ShouldBe(expected, what);
                                        wb.ShouldBe(expected, what);
                                    }

                                    var expected16 = new ushort[width * 4];
                                    AvifDecoder.RenderRowRgba16<ushort, ushort>(yw, yStride, mono ? null : cbw, mono ? null : crw, cStride,
                                        aRef, aStride, aBd, aFull, mono, subX, subY, in k16, prem, y, expected16);
                                    var got16 = new ushort[width * 4];
                                    AvifDecoder.RenderRowRgba16<byte, ushort>(yb, yStride, mono ? null : cbb, mono ? null : crb, cStride,
                                        aRef, aStride, aBd, aFull, mono, subX, subY, in k16, prem, y, got16);
                                    got16.ShouldBe(expected16, what);
                                    if (alphaKind != 10)
                                    {
                                        var gotBB16 = new ushort[width * 4];
                                        AvifDecoder.RenderRowRgba16<byte, byte>(yb, yStride, mono ? null : cbb, mono ? null : crb, cStride,
                                            aByte, aStride, aBd, aFull, mono, subX, subY, in k16, prem, y, gotBB16);
                                        gotBB16.ShouldBe(expected16, what);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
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
