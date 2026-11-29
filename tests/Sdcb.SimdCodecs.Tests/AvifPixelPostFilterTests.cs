using System.Runtime.Intrinsics;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The post-filters generic over the sample type (loop restoration rows, superres rows): the byte instantiation
/// gives exactly the ushort one's values on the same 8-bit samples, and the byte vector kernels equal their scalar
/// twins.
/// </summary>
public sealed class AvifPixelPostFilterTests
{
    private const int BitDepth = 8;

    private static ushort[] Widen(byte[] b) => Array.ConvertAll(b, v => (ushort)v);

    private static byte[] RandomBytes(Random rng, int n)
    {
        var b = new byte[n];
        rng.NextBytes(b);
        return b;
    }

    [Fact]
    public void LoopRestorationRows_ByteEqualsUshort()
    {
        var rng = new Random(800);
        int maxSample = (1 << BitDepth) - 1;
        const int round0 = 3, round1 = 11;
        int offset = 1 << (BitDepth + 7 - round0 - 1);
        int minInter = -offset, maxInter = (1 << (BitDepth + 1 + 7 - round0)) - 1 - offset;
        bool vector = Vector128.IsHardwareAccelerated;
        foreach (int w in new[] { 1, 3, 4, 7, 32, 61, 64 })
        {
            for (int trial = 0; trial < 20; trial++)
            {
                string what = $"w={w} trial={trial}";
                int c0 = rng.Next(-5, 11), c1 = rng.Next(-23, 9), c2 = rng.Next(-17, 47);
                int[] f = [c0, c1, c2, 128 - 2 * (c0 + c1 + c2), c2, c1, c0];

                // Wiener horizontal: samples in, intermediate ints out.
                byte[] row8 = RandomBytes(rng, w + 6);
                ushort[] row16 = Widen(row8);
                var h16 = new int[w];
                Av1LoopRestoration.WienerRowHScalar<ushort>(row16, h16, f, round0, minInter, maxInter, 0);
                var h8 = new int[w];
                Av1LoopRestoration.WienerRowHScalar<byte>(row8, h8, f, round0, minInter, maxInter, 0);
                h8.ShouldBe(h16, "H scalar " + what);
                if (vector)
                {
                    var hV8 = new int[w];
                    int done = Av1LoopRestoration.WienerRowHVector<byte>(row8, hV8, f, round0, minInter, maxInter);
                    Av1LoopRestoration.WienerRowHScalar<byte>(row8, hV8, f, round0, minInter, maxInter, done);
                    hV8.ShouldBe(h16, "H vector " + what);
                }

                // Wiener vertical: intermediate ints in, samples out.
                var inter = new int[w * 7];
                for (int i = 0; i < inter.Length; i++) inter[i] = rng.Next(minInter, maxInter + 1);
                var v16 = new ushort[w];
                Av1LoopRestoration.WienerRowVScalar<ushort>(inter, 0, w, f, round1, maxSample, v16, 0);
                var v8 = new byte[w];
                Av1LoopRestoration.WienerRowVScalar<byte>(inter, 0, w, f, round1, maxSample, v8, 0);
                Widen(v8).ShouldBe(v16, "V scalar " + what);
                if (vector)
                {
                    var vV8 = new byte[w];
                    int done = Av1LoopRestoration.WienerRowVVector<byte>(inter, 0, w, f, round1, maxSample, vV8);
                    Av1LoopRestoration.WienerRowVScalar<byte>(inter, 0, w, f, round1, maxSample, vV8, done);
                    vV8.ShouldBe(v8, "V vector " + what);
                }

                // SGR filter rows (three modes) and the projection.
                var a3 = new int[3][];
                var b3 = new int[3][];
                for (int k = 0; k < 3; k++)
                {
                    a3[k] = new int[w + 2];
                    b3[k] = new int[w + 2];
                    for (int i = 0; i < w + 2; i++) { a3[k][i] = rng.Next(1, 257); b3[k][i] = rng.Next(0, 1 << (BitDepth + 9)); }
                }
                byte[] cdef8 = RandomBytes(rng, w);
                ushort[] cdef16 = Widen(cdef8);
                for (int mode = 0; mode < 3; mode++)
                {
                    int totalShift = mode == 1 ? 8 : 9;
                    var o16 = new int[w];
                    Av1LoopRestoration.SgrFilterRowScalar<ushort>(a3[0], a3[1], a3[2], b3[0], b3[1], b3[2], cdef16, o16, mode, totalShift, 0);
                    var o8 = new int[w];
                    Av1LoopRestoration.SgrFilterRowScalar<byte>(a3[0], a3[1], a3[2], b3[0], b3[1], b3[2], cdef8, o8, mode, totalShift, 0);
                    o8.ShouldBe(o16, $"SGR scalar mode={mode} " + what);
                    if (vector)
                    {
                        var oV8 = new int[w];
                        int done = Av1LoopRestoration.SgrFilterRowVector<byte>(a3[0], a3[1], a3[2], b3[0], b3[1], b3[2], cdef8, oV8, mode, totalShift);
                        Av1LoopRestoration.SgrFilterRowScalar<byte>(a3[0], a3[1], a3[2], b3[0], b3[1], b3[2], cdef8, oV8, mode, totalShift, done);
                        oV8.ShouldBe(o16, $"SGR vector mode={mode} " + what);
                    }
                }

                int w0 = rng.Next(-96, 32), w1 = rng.Next(-32, 96), w2 = 128 - w0 - w1;
                var f0 = new int[w];
                var f1 = new int[w];
                for (int i = 0; i < w; i++) { f0[i] = rng.Next(-(1 << (BitDepth + 5)), 1 << (BitDepth + 5)); f1[i] = rng.Next(-(1 << (BitDepth + 5)), 1 << (BitDepth + 5)); }
                foreach ((int[]? g0, int[]? g1) in new[] { (f0, f1), (f0, (int[]?)null), ((int[]?)null, f1) })
                {
                    var c16 = new ushort[w];
                    Av1LoopRestoration.SgrCombineScalar<ushort>(cdef16, g0, g1, w0, w1, w2, maxSample, c16, 0);
                    var c8 = new byte[w];
                    Av1LoopRestoration.SgrCombineScalar<byte>(cdef8, g0, g1, w0, w1, w2, maxSample, c8, 0);
                    Widen(c8).ShouldBe(c16, "combine scalar " + what);
                    if (vector)
                    {
                        var cV8 = new byte[w];
                        int done = Av1LoopRestoration.SgrCombineVector<byte>(cdef8, g0, g1, w0, w1, w2, maxSample, cV8);
                        Av1LoopRestoration.SgrCombineScalar<byte>(cdef8, g0, g1, w0, w1, w2, maxSample, cV8, done);
                        cV8.ShouldBe(c8, "combine vector " + what);
                    }
                }
            }
        }
    }

    [Fact]
    public void SuperresRow_ByteEqualsUshort()
    {
        var rng = new Random(801);
        foreach (int down in new[] { 8, 17, 40, 64, 99 })
        {
            // Every superres denominator 9 .. 16 over 8 (§7.16 / §5.9.8): upscaled width = down * denom / 8.
            for (int denom = 9; denom <= 16; denom++)
            {
                int up = (down * denom + 4) / 8;
                long stepX = (((long)down << 14) + (up / 2)) / up;
                long err = up * stepX - ((long)down << 14);
                long initialSubpelX = ((-(((long)up - down) << 13) + up / 2) / up + (1 << 7) - err / 2) & ((1 << 14) - 1);
                int maxX = ((down + 3) & ~3) - 1;
                int stride = Math.Max(up, maxX + 1);
                const int rows = 3;
                byte[] src8 = RandomBytes(rng, stride * rows);
                ushort[] src16 = Widen(src8);
                var dst8 = new byte[stride * rows];
                var dst16 = new ushort[stride * rows];
                for (int y = 0; y < rows; y++)
                {
                    Av1Superres.UpscaleRow(src8, dst8, stride, y, up, initialSubpelX, stepX, maxX, BitDepth);
                    Av1Superres.UpscaleRow(src16, dst16, stride, y, up, initialSubpelX, stepX, maxX, BitDepth);
                }
                Widen(dst8).ShouldBe(dst16, $"down={down} denom={denom}");
            }
        }
    }
}
