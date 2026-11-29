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

    private static ushort[] Widen(byte[] b) => Array.ConvertAll(b, v => (ushort)v);
}
