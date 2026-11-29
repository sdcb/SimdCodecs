using System.Runtime.Intrinsics;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// CDEF over byte planes (the 8-bit pipeline) against the same code over ushort planes holding the same 8-bit values:
/// the direction search and every filter kernel (interior 8xH on both vector widths, interior 4x4, the padded edge
/// kernel, the scalar twin, and the dispatching <see cref="Av1Cdef.FilterBlock{T}"/>) give identical samples, and the
/// byte vector kernels equal the byte scalar twin.
/// </summary>
public sealed class AvifPixelCdefTests
{
    private const int Stride = 64, Rows = 64;

    private static (byte[] Bytes, ushort[] Words) RandomPlane(Random rng, int length)
    {
        var bytes = new byte[length];
        int baseV = rng.Next(256);
        int noise = rng.Next(3) switch { 0 => 255, 1 => 1 << rng.Next(5), _ => rng.Next(1, 40) };
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)Math.Clamp(baseV + rng.Next(-noise, noise + 1), 0, 255);
        var words = new ushort[length];
        for (int i = 0; i < length; i++)
            words[i] = bytes[i];
        return (bytes, words);
    }

    private static ushort[] Widen(byte[] b)
    {
        var w = new ushort[b.Length];
        for (int i = 0; i < b.Length; i++)
            w[i] = b[i];
        return w;
    }

    [Fact]
    public void FindDirection_ByteEqualsUshort()
    {
        var rng = new Random(9101);
        for (int trial = 0; trial < 3000; trial++)
        {
            var (bytes, words) = RandomPlane(rng, Stride * Rows);
            // Mostly in range; sometimes so close to the end that the vector path falls back to the scalar one.
            int x0 = rng.Next(Stride - 8 + 1), y0 = rng.Next(Rows - 8 + 1);

            Av1Cdef.FindDirectionScalar(words, Stride, x0, y0, 0, out int dirW, out int varW);
            Av1Cdef.FindDirectionScalar(bytes, Stride, x0, y0, 0, out int dirB, out int varB);
            (dirB, varB).ShouldBe((dirW, varW), $"scalar at ({x0},{y0})");

            if (Vector128.IsHardwareAccelerated)
            {
                Av1Cdef.FindDirectionV128(bytes, Stride, x0, y0, 0, out int dirBV, out int varBV);
                (dirBV, varBV).ShouldBe((dirW, varW), $"byte vector at ({x0},{y0})");
                Av1Cdef.FindDirectionV128(words, Stride, x0, y0, 0, out int dirWV, out int varWV);
                (dirWV, varWV).ShouldBe((dirW, varW), $"ushort vector at ({x0},{y0})");
            }
        }
    }

    private record struct Strengths(int TapSet, int PriStr, int PriDampAdj, int SecStr, int SecDampAdj, int Dir, string Text);

    private static Strengths RandomStrengths(Random rng)
    {
        int[] secValues = [0, 1, 2, 4];
        int priStr = rng.Next(16);
        if (priStr != 0 && rng.Next(2) == 0)
            priStr = (priStr * (4 + rng.Next(13)) + 8) >> 4; // the variance adjustment
        int secStr = secValues[rng.Next(4)];
        int damping = 3 + rng.Next(4) - rng.Next(2);
        int tapSet = priStr & 1;
        int priDampAdj = priStr != 0 ? Math.Max(0, damping - Av1Constants.FloorLog2(priStr)) : 0;
        int secDampAdj = secStr != 0 ? Math.Max(0, damping - Av1Constants.FloorLog2(secStr)) : 0;
        int dir = rng.Next(8);
        return new(tapSet, priStr, priDampAdj, secStr, secDampAdj, dir, $"pri={priStr} sec={secStr} damp={damping} dir={dir}");
    }

    [Fact]
    public void FilterBlock_ByteEqualsUshort()
    {
        var rng = new Random(9102);
        int[] secValues = [0, 1, 2, 4];
        for (int trial = 0; trial < 4000; trial++)
        {
            var (bytes, words) = RandomPlane(rng, Stride * Rows);
            int miRows = 4 + rng.Next(9), miCols = 4 + rng.Next(9);
            int subX = rng.Next(2), subY = subX == 0 ? 0 : rng.Next(2); // 4:4:4, 4:2:2, 4:2:0
            if (rng.Next(3) == 0) subX = subY = 0;
            int r = rng.Next((miRows + 1) >> 1) << 1, c = rng.Next((miCols + 1) >> 1) << 1;
            int priStr = rng.Next(16);
            int secStr = secValues[rng.Next(4)];
            int damping = 3 + rng.Next(4) - rng.Next(2);
            int dir = rng.Next(8);

            var dstW = (ushort[])words.Clone();
            Av1Cdef.FilterBlock(words, dstW, Stride, miRows, miCols, subX, subY, 0, r, c, priStr, secStr, damping, dir);
            var dstB = (byte[])bytes.Clone();
            Av1Cdef.FilterBlock(bytes, dstB, Stride, miRows, miCols, subX, subY, 0, r, c, priStr, secStr, damping, dir);
            // A block past an odd mi count reaches outside the frame; the padded kernel's samples there are
            // don't-care (the sentinel, narrowed differently per sample type), so only the frame is compared.
            int maxX = (miCols * 4) >> subX, maxY = (miRows * 4) >> subY;
            var wideB = Widen(dstB);
            for (int y = maxY; y < Rows; y++)
                Array.Clear(wideB, y * Stride, Stride);
            for (int y = maxY; y < Rows; y++)
                Array.Clear(dstW, y * Stride, Stride);
            for (int y = 0; y < maxY; y++)
            {
                Array.Clear(wideB, y * Stride + maxX, Stride - maxX);
                Array.Clear(dstW, y * Stride + maxX, Stride - maxX);
            }
            wideB.ShouldBe(dstW, $"mi {miRows}x{miCols} sub {subX},{subY} at mi ({r},{c}) pri={priStr} sec={secStr} damp={damping} dir={dir}");
        }
    }

    [Fact]
    public void FilterKernels_ByteEqualsUshortAndScalar()
    {
        var rng = new Random(9103);
        for (int trial = 0; trial < 3000; trial++)
        {
            var (bytes, words) = RandomPlane(rng, Stride * Rows);
            var s = RandomStrengths(rng);
            int dirSec1 = (s.Dir + 6) & 7, dirSec2 = (s.Dir + 2) & 7;

            // Interior: the block and its 2-sample border inside the plane.
            int h8 = rng.Next(2) == 0 ? 4 : 8;
            int x0 = 2 + rng.Next(Stride - 8 - 4 + 1), y0 = 2 + rng.Next(Rows - 8 - 4 + 1);
            var expectedW = (ushort[])words.Clone();
            Av1Cdef.FilterBlockScalar(words, expectedW, Stride, x0, y0, 8, h8, int.MaxValue, int.MaxValue, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
            var expectedB = (byte[])bytes.Clone();
            Av1Cdef.FilterBlockScalar(bytes, expectedB, Stride, x0, y0, 8, h8, int.MaxValue, int.MaxValue, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
            Widen(expectedB).ShouldBe(expectedW, $"scalar 8x{h8} at ({x0},{y0}) {s.Text}");

            if (Vector256.IsHardwareAccelerated)
            {
                var actual = (byte[])bytes.Clone();
                Av1Cdef.FilterInterior8xH_V256(bytes, actual, Stride, x0, y0, h8, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                actual.ShouldBe(expectedB, $"V256 8x{h8} at ({x0},{y0}) {s.Text}");
                var actualW = (ushort[])words.Clone();
                Av1Cdef.FilterInterior8xH_V256(words, actualW, Stride, x0, y0, h8, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                actualW.ShouldBe(expectedW, $"V256 ushort 8x{h8} at ({x0},{y0}) {s.Text}");
            }
            if (Vector128.IsHardwareAccelerated)
            {
                var actual = (byte[])bytes.Clone();
                Av1Cdef.FilterInterior8xH_V128(bytes, actual, Stride, x0, y0, h8, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                actual.ShouldBe(expectedB, $"V128 8x{h8} at ({x0},{y0}) {s.Text}");
                var actualW = (ushort[])words.Clone();
                Av1Cdef.FilterInterior8xH_V128(words, actualW, Stride, x0, y0, h8, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                actualW.ShouldBe(expectedW, $"V128 ushort 8x{h8} at ({x0},{y0}) {s.Text}");

                var exp4 = (byte[])bytes.Clone();
                Av1Cdef.FilterBlockScalar(bytes, exp4, Stride, x0, y0, 4, 4, int.MaxValue, int.MaxValue, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                var act4 = (byte[])bytes.Clone();
                Av1Cdef.FilterInterior4x4_V128(bytes, act4, Stride, x0, y0, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                act4.ShouldBe(exp4, $"V128 4x4 at ({x0},{y0}) {s.Text}");
                var act4W = (ushort[])words.Clone();
                Av1Cdef.FilterInterior4x4_V128(words, act4W, Stride, x0, y0, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                act4W.ShouldBe(Widen(exp4), $"V128 ushort 4x4 at ({x0},{y0}) {s.Text}");
            }

            // Padded: near an edge or corner of a maxX x maxY frame (or inside it), any block size.
            int w = rng.Next(2) == 0 ? 4 : 8, h = rng.Next(2) == 0 ? 4 : 8;
            int maxX = 16 + rng.Next(16), maxY = 16 + rng.Next(16);
            int px = rng.Next(4) switch { 0 => 0, 1 => maxX - w, 2 => rng.Next(0, 3), _ => rng.Next(0, maxX - w + 1) };
            int py = rng.Next(4) switch { 0 => 0, 1 => maxY - h, 2 => rng.Next(0, 3), _ => rng.Next(0, maxY - h + 1) };
            var padExpW = (ushort[])words.Clone();
            Av1Cdef.FilterBlockScalar(words, padExpW, Stride, px, py, w, h, maxX, maxY, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
            var padExpB = (byte[])bytes.Clone();
            Av1Cdef.FilterBlockScalar(bytes, padExpB, Stride, px, py, w, h, maxX, maxY, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
            Widen(padExpB).ShouldBe(padExpW, $"scalar padded {w}x{h} at ({px},{py}) in {maxX}x{maxY} {s.Text}");
            if (Vector128.IsHardwareAccelerated)
            {
                var padAct = (byte[])bytes.Clone();
                Av1Cdef.FilterPaddedV128(bytes, padAct, Stride, px, py, w, h, maxX, maxY, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                padAct.ShouldBe(padExpB, $"padded {w}x{h} at ({px},{py}) in {maxX}x{maxY} {s.Text}");
                var padActW = (ushort[])words.Clone();
                Av1Cdef.FilterPaddedV128(words, padActW, Stride, px, py, w, h, maxX, maxY, s.TapSet, s.PriStr, s.PriDampAdj, s.SecStr, s.SecDampAdj, s.Dir, dirSec1, dirSec2);
                padActW.ShouldBe(padExpW, $"padded ushort {w}x{h} at ({px},{py}) in {maxX}x{maxY} {s.Text}");
            }
        }
    }
}
