using System.Runtime.Intrinsics;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The AV1 deblocking filter over byte planes (8-bit sequences) against the same filter over ushort planes: for every
/// filter length and direction, the byte instantiation of the vector kernel and of the scalar twin write exactly the
/// samples the ushort ones write on the same 8-bit input, and the byte vector kernel equals the byte scalar twin.
/// </summary>
public sealed class AvifPixelLoopFilterTests
{
    public static TheoryData<int, int> Lengths() => new()
    {
        { 0, 4 }, { 0, 8 }, { 0, 16 }, // luma: 4, 8 and 16 taps
        { 1, 4 }, { 1, 8 },           // chroma: 4 and 6 taps
    };

    [Theory]
    [MemberData(nameof(Lengths))]
    public void DeblockEdge_ByteEqualsUshort(int plane, int filterSize)
    {
        var rng = new Random(7000 + plane * 10 + filterSize);
        const int stride = 48, size = stride * 48, bitDepth = 8;
        for (int trial = 0; trial < 400; trial++)
        {
            // Smooth ramps with small noise reach the flat / flat2 filters; rough content the narrow one and the masks.
            var wide = new ushort[size];
            int baseV = rng.Next(256);
            int noise = trial % 4 == 0 ? 255 : 1 << rng.Next(3);
            int slope = rng.Next(-3, 4);
            for (int i = 0; i < size; i++)
                wide[i] = (ushort)Math.Clamp(baseV + slope * (i % stride) + rng.Next(-noise, noise + 1), 0, 255);
            byte[] narrow = Array.ConvertAll(wide, v => (byte)v);
            int lvl = rng.Next(1, 64);
            int sharp = rng.Next(8);
            int shift = sharp > 4 ? 2 : sharp > 0 ? 1 : 0;
            int limit = sharp > 0 ? Math.Clamp(lvl >> shift, 1, 9 - sharp) : Math.Max(1, lvl >> shift);
            int blimit = 2 * (lvl + 2) + limit, thresh = lvl >> 4;
            foreach ((int dx, int dy) in new[] { (1, 0), (0, 1) })
            {
                int x = 16 + rng.Next(8), y = 16 + rng.Next(8);
                string what = $"plane={plane} size={filterSize} d=({dx},{dy}) trial={trial}";

                var expected = (ushort[])wide.Clone();
                Av1LoopFilter.FilterEdgeScalar(expected, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);

                var scalar8 = (byte[])narrow.Clone();
                Av1LoopFilter.FilterEdgeScalar(scalar8, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);
                Widen(scalar8).ShouldBe(expected, "byte scalar vs ushort scalar " + what);

                var vector16 = (ushort[])wide.Clone();
                Av1LoopFilter.FilterEdgeVector(vector16, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);
                var vector8 = (byte[])narrow.Clone();
                Av1LoopFilter.FilterEdgeVector(vector8, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);
                Widen(vector8).ShouldBe(vector16, "byte vector vs ushort vector " + what);
                vector8.ShouldBe(scalar8, "byte vector vs byte scalar " + what);

                // The dispatching entry point takes whichever kernel this tier has.
                var dispatched8 = (byte[])narrow.Clone();
                Av1LoopFilter.FilterEdge(dispatched8, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);
                dispatched8.ShouldBe(scalar8, "byte dispatched vs byte scalar " + what);
            }
        }
    }

    /// <summary>
    /// Edges whose taps reach the first or last sample of the plane: the vector kernel's range check at its limits, where a
    /// byte plane reads and writes the same indices as a ushort one.
    /// </summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public void DeblockEdge_AtPlaneBounds_ByteEqualsUshort(int plane, int filterSize)
    {
        if (!Vector128.IsHardwareAccelerated)
            return; // only the vector kernel has a range check to exercise
        var rng = new Random(8000 + plane * 10 + filterSize);
        const int stride = 16, rows = 16, bitDepth = 8;
        for (int trial = 0; trial < 200; trial++)
        {
            var wide = new ushort[stride * rows];
            int baseV = rng.Next(256);
            for (int i = 0; i < wide.Length; i++)
                wide[i] = (ushort)Math.Clamp(baseV + rng.Next(-2, 3), 0, 255);
            byte[] narrow = Array.ConvertAll(wide, v => (byte)v);
            int reach = filterSize == 16 && plane == 0 ? 8 : 4;
            foreach ((int dx, int dy) in new[] { (1, 0), (0, 1) })
            {
                // Vertical edge at the left / right end of the first / last rows; horizontal edge at the top / bottom.
                int x = dx == 1 ? (trial % 2 == 0 ? reach : stride - reach) : rng.Next(0, stride - 3);
                int y = dy == 1 ? (trial % 2 == 0 ? reach : rows - reach) : (trial % 2 == 0 ? 0 : rows - 4);
                var vector16 = (ushort[])wide.Clone();
                Av1LoopFilter.FilterEdgeVector(vector16, stride, bitDepth, plane, x, y, 1, 30, 0, dx, dy, filterSize);
                var vector8 = (byte[])narrow.Clone();
                Av1LoopFilter.FilterEdgeVector(vector8, stride, bitDepth, plane, x, y, 1, 30, 0, dx, dy, filterSize);
                Widen(vector8).ShouldBe(vector16, $"plane={plane} size={filterSize} d=({dx},{dy}) x={x} y={y} trial={trial}");
            }
        }
    }

    public static TheoryData<int, int> PairCases()
    {
        var data = new TheoryData<int, int>();
        foreach (int depth in new[] { 8, 10, 12 })
        {
            data.Add(depth, 0);
            data.Add(depth, 1);
        }
        return data;
    }

    /// <summary>
    /// Two edge segments through the pair kernel, each with its own limits and filter size (vertical edges four or more
    /// rows apart, horizontal edges in disjoint columns, adjacent ones included), equal the scalar twin run on each in
    /// turn, on ushort planes at every bit depth and on byte planes at 8 bits.
    /// </summary>
    [Theory]
    [MemberData(nameof(PairCases))]
    public void DeblockPair_VectorEqualsScalar(int bitDepth, int plane)
    {
        if (!Vector128.IsHardwareAccelerated)
            return;
        var rng = new Random(9000 + bitDepth * 10 + plane);
        const int stride = 64, size = stride * 64;
        int maxSample = (1 << bitDepth) - 1;
        int[] sizes = plane == 0 ? [4, 8, 16] : [4, 8];
        for (int trial = 0; trial < 1500; trial++)
        {
            var buf = new ushort[size];
            int baseV = rng.Next(maxSample + 1);
            int noise = trial % 4 == 0 ? maxSample : 1 << Math.Max(0, bitDepth - 8 + rng.Next(3));
            int slope = rng.Next(-3, 4);
            for (int i = 0; i < size; i++)
                buf[i] = (ushort)Math.Clamp(baseV + slope * (i % stride) + rng.Next(-noise, noise + 1), 0, maxSample);
            bool vertical = rng.Next(2) == 0;
            int fsA = sizes[rng.Next(sizes.Length)], fsB = sizes[rng.Next(sizes.Length)];
            int limA = RandomLimits(rng), limB = RandomLimits(rng);
            int xA = 16 + rng.Next(8), yA = 16 + rng.Next(8), xB, yB;
            if (vertical)
            {
                xB = 16 + rng.Next(24);
                yB = yA + 4 + rng.Next(16);
            }
            else
            {
                xB = rng.Next(3) == 0 ? xA + 4 : xA + 4 + rng.Next(24);
                yB = rng.Next(2) == 0 ? yA : 16 + rng.Next(24);
            }
            int dx = vertical ? 1 : 0, dy = vertical ? 0 : 1;
            string what = $"{bitDepth}-bit plane={plane} vertical={vertical} A=({xA},{yA},{fsA}) B=({xB},{yB},{fsB}) trial={trial}";

            var expected = (ushort[])buf.Clone();
            Av1LoopFilter.FilterEdgeScalar(expected, stride, bitDepth, plane, xA, yA, limA & 0xFF, (limA >> 8) & 0xFF, limA >> 16, dx, dy, fsA);
            Av1LoopFilter.FilterEdgeScalar(expected, stride, bitDepth, plane, xB, yB, limB & 0xFF, (limB >> 8) & 0xFF, limB >> 16, dx, dy, fsB);
            var actual = (ushort[])buf.Clone();
            Av1LoopFilter.FilterPairVector(actual, stride, bitDepth, plane, vertical, yA * stride + xA, limA, fsA, yB * stride + xB, limB, fsB);
            actual.ShouldBe(expected, what);

            if (bitDepth == 8)
            {
                byte[] narrow = Array.ConvertAll(buf, v => (byte)v);
                Av1LoopFilter.FilterPairVector(narrow, stride, bitDepth, plane, vertical, yA * stride + xA, limA, fsA, yB * stride + xB, limB, fsB);
                Widen(narrow).ShouldBe(expected, "byte " + what);
            }
        }
    }

    private static int RandomLimits(Random rng)
    {
        int lvl = rng.Next(1, 64);
        int sharp = rng.Next(8);
        int shift = sharp > 4 ? 2 : sharp > 0 ? 1 : 0;
        int limit = sharp > 0 ? Math.Clamp(lvl >> shift, 1, 9 - sharp) : Math.Max(1, lvl >> shift);
        return limit | (2 * (lvl + 2) + limit) << 8 | (lvl >> 4) << 16;
    }

    private static ushort[] Widen(byte[] b) => Array.ConvertAll(b, v => (ushort)v);
}
