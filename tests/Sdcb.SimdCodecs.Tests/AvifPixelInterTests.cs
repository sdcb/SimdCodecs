using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The AV1 inter-prediction kernels generic over the plane sample type: the byte and ushort instantiations, fed the
/// same random 8-bit samples, give the same predictions and the same plane writes, and the byte vector kernels equal
/// the byte scalar twins (convolution in every direction, edge copies, single / compound writes and blends, OBMC, mask
/// blend, block warp).
/// </summary>
public sealed class AvifPixelInterTests
{
    private const int Stride = 160, Rows = 150, MaxSample = 255;
    private const int Round0 = 3; // InterRound0 at 8 bits

    private static (byte[] B, ushort[] U) RandomPlane(Random rng, int length)
    {
        var b = new byte[length];
        rng.NextBytes(b);
        return (b, Array.ConvertAll(b, v => (ushort)v));
    }

    private static int[] Ints(byte[] a) => Array.ConvertAll(a, v => (int)v);
    private static int[] Ints(ushort[] a) => Array.ConvertAll(a, v => (int)v);

    private static int[] RandomInts(Random rng, int length, int min, int max)
    {
        var a = new int[length];
        for (int i = 0; i < length; i++)
            a[i] = rng.Next(min, max + 1);
        return a;
    }

    public static TheoryData<int> Rounds1() => new() { 11, 7 }; // single, compound

    [Theory]
    [MemberData(nameof(Rounds1))]
    public void Convolution_ByteEqualsUshort_VectorEqualsScalar(int round1)
    {
        var rng = new Random(round1);
        var (planeB, planeU) = RandomPlane(rng, Stride * Rows);
        const int lastX = Stride - 1, lastY = Rows - 1;
        var interB = new int[288 * 128];
        var interU = new int[288 * 128];
        foreach (int w in new[] { 4, 8, 16, 32, 64, 128 })
        {
            foreach (int h in new[] { 4, 8, 16, 32 })
            {
                if (w + 7 > Stride) continue;
                for (int trial = 0; trial < 24; trial++)
                {
                    int hFilter = rng.Next(w <= 4 ? 4 : 0, w <= 4 ? 6 : 3);
                    int vFilter = rng.Next(h <= 4 ? 4 : 0, h <= 4 ? 6 : 3);
                    // Every third trial horizontal-only, every third vertical-only, the rest 2D.
                    int phaseX = trial % 3 == 1 ? 0 : rng.Next(1, 16);
                    int phaseY = trial % 3 == 2 ? 0 : rng.Next(1, 16);
                    int xInt = rng.Next(3, lastX - w - 3 + 1);
                    int yInt = rng.Next(-8, lastY + 8); // rows clamp
                    int x = (xInt << 10) | (phaseX << 6) | rng.Next(64);
                    int y = (yInt << 10) | (phaseY << 6) | rng.Next(64);
                    string what = $"{w}x{h} r1={round1} f={hFilter},{vFilter} phase={phaseX},{phaseY} trial={trial}";

                    var expected = new int[w * h];
                    Av1InterPredict.PredictScalar(planeU, Stride, lastX, lastY, x, y, 1024, 1024, w, h, hFilter, vFilter, Round0, round1, interU, expected);
                    var scalarB = new int[w * h];
                    Av1InterPredict.PredictScalar(planeB, Stride, lastX, lastY, x, y, 1024, 1024, w, h, hFilter, vFilter, Round0, round1, interB, scalarB);
                    scalarB.ShouldBe(expected, what + " scalar byte");

                    foreach (bool wide in Avx2.IsSupported && w >= 8 ? new[] { false, true } : new[] { false })
                    {
                        var vecB = new int[w * h];
                        Av1InterPredict.PredictUnscaled(planeB, Stride, lastY, xInt, yInt, phaseX, phaseY, w, h, hFilter, vFilter, Round0, round1, interB, vecB, wide);
                        vecB.ShouldBe(expected, what + (wide ? " V256 byte" : " V128 byte"));
                        var vecU = new int[w * h];
                        Av1InterPredict.PredictUnscaled(planeU, Stride, lastY, xInt, yInt, phaseX, phaseY, w, h, hFilter, vFilter, Round0, round1, interU, vecU, wide);
                        vecU.ShouldBe(expected, what + (wide ? " V256 ushort" : " V128 ushort"));
                    }

                    // Scaled steps (the scalar path only).
                    int xStep = rng.Next(512, 2049), yStep = rng.Next(512, 2049);
                    var scaledU = new int[w * h];
                    var scaledB = new int[w * h];
                    Av1InterPredict.PredictScalar(planeU, Stride, lastX, lastY, x - (20 << 10), y, xStep, yStep, w, h, hFilter, vFilter, Round0, round1, interU, scaledU);
                    Av1InterPredict.PredictScalar(planeB, Stride, lastX, lastY, x - (20 << 10), y, xStep, yStep, w, h, hFilter, vFilter, Round0, round1, interB, scaledB);
                    scaledB.ShouldBe(scaledU, what + " scaled");
                }
            }
        }
    }

    [Fact]
    public void EdgeBlock_And_IntegerCopy_ByteEqualsUshort()
    {
        var rng = new Random(7);
        var (planeB, planeU) = RandomPlane(rng, Stride * Rows);
        const int lastX = Stride - 1, lastY = Rows - 1;
        var edgeB = new byte[135 * 136];
        var edgeU = new ushort[135 * 136];
        var interB = new int[288 * 128];
        foreach (int w in new[] { 4, 8, 16, 64 })
        {
            for (int trial = 0; trial < 40; trial++)
            {
                int h = 8;
                // Blocks hanging over the left or right edge: the edge copy clamps their columns.
                int xInt = trial % 2 == 0 ? rng.Next(-w - 4, 3) : rng.Next(lastX - w - 2, lastX + 4);
                int yInt = rng.Next(-10, lastY + 10);
                int phaseX = rng.Next(16), phaseY = rng.Next(1, 16);
                int cols = w + 8;
                Av1InterPredict.BuildEdgeBlock(planeB, Stride, lastX, lastY, xInt - 3, yInt - 3, cols, h + 7, edgeB);
                Av1InterPredict.BuildEdgeBlock(planeU, Stride, lastX, lastY, xInt - 3, yInt - 3, cols, h + 7, edgeU);
                Ints(edgeB).AsSpan(0, cols * (h + 7)).ToArray().ShouldBe(Ints(edgeU).AsSpan(0, cols * (h + 7)).ToArray(), $"edge w={w} trial={trial}");

                // The prediction from the edge copy equals the scalar per-tap clamps on the plane.
                int x = (xInt << 10) | (phaseX << 6), y = (yInt << 10) | (phaseY << 6);
                var expected = new int[w * h];
                Av1InterPredict.PredictScalar(planeB, Stride, lastX, lastY, x, y, 1024, 1024, w, h, w <= 4 ? 4 : 0, 0, Round0, 11, interB, expected);
                var vecB = new int[w * h];
                Av1InterPredict.PredictUnscaled(edgeB, cols, h + 6, 3, 3, phaseX, phaseY, w, h, w <= 4 ? 4 : 0, 0, Round0, 11, interB, vecB, wide: false);
                vecB.ShouldBe(expected, $"edge prediction w={w} trial={trial}");
            }

            // Integer copy: the widened row.
            foreach (int shift in new[] { 0, 4 })
            {
                int off = rng.Next(0, Stride * Rows - w);
                var expected = new int[w];
                Av1InterPredict.WidenRowScalar<ushort>(planeU.AsSpan(off, w), expected, shift, 0);
                var scalarB = new int[w];
                Av1InterPredict.WidenRowScalar<byte>(planeB.AsSpan(off, w), scalarB, shift, 0);
                scalarB.ShouldBe(expected);
                var vecB = new int[w];
                Av1InterPredict.WidenRow<byte>(planeB.AsSpan(off, w), vecB, shift);
                vecB.ShouldBe(expected);
                int done = Av1InterPredict.WidenRowVector<byte>(planeB.AsSpan(off, w), vecB, shift);
                done.ShouldBe(w & ~7);
                vecB.ShouldBe(expected);
            }
        }
    }

    /// <summary>One write kernel over a byte and a ushort plane holding the same random samples.</summary>
    private delegate void Writer<T>(T[] dst, int x, int y, int w, int h) where T : unmanaged;

    private static void CheckWrite(Random rng, string what, int w, int h, Writer<byte> scalarB, Writer<byte>? vecB, Writer<ushort> scalarU, Writer<ushort>? vecU)
    {
        var (planeB, planeU) = RandomPlane(rng, Stride * Rows);
        int x = rng.Next(0, Stride - w + 1), y = rng.Next(0, Rows - h + 1);
        var expectedU = (ushort[])planeU.Clone();
        scalarU(expectedU, x, y, w, h);
        int[] expected = Ints(expectedU);
        var sB = (byte[])planeB.Clone();
        scalarB(sB, x, y, w, h);
        Ints(sB).ShouldBe(expected, what + " scalar byte");
        if (vecB is not null)
        {
            var vB = (byte[])planeB.Clone();
            vecB(vB, x, y, w, h);
            Ints(vB).ShouldBe(expected, what + " vector byte");
            var vU = (ushort[])planeU.Clone();
            vecU!(vU, x, y, w, h);
            Ints(vU).ShouldBe(expected, what + " vector ushort");
        }
    }

    public static TheoryData<int, string> WriteCases()
    {
        var data = new TheoryData<int, string>();
        foreach (int w in new[] { 2, 4, 8, 16, 32, 128 })
        {
            foreach (string tier in new[] { "scalar", "V128", "V256" })
                data.Add(w, tier);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(WriteCases))]
    public void Writes_And_Blends_ByteEqualsUshort(int w, string tier)
    {
        bool reachable = tier switch
        {
            "V128" => w >= 4,
            "V256" => Avx2.IsSupported && w >= 8,
            _ => true,
        };
        if (!reachable)
            return;
        bool vector = tier != "scalar";
        bool v256 = tier == "V256";
        var rng = new Random(w * 31 + tier.Length);
        foreach (int h in new[] { 2, 4, 8, 32 })
        {
            for (int trial = 0; trial < 6; trial++)
            {
                string what = $"{w}x{h} {tier} trial={trial}";
                // Single: predictions around the sample range, some out of it (the clamp acts).
                int[] p0 = RandomInts(rng, w * h, -60, MaxSample + 60);
                CheckWrite(rng, what + " single", w, h,
                    (d, x, y, ww, hh) => Av1InterPredict.WriteSingleScalar(p0, d, Stride, x, y, ww, hh, MaxSample),
                    !vector ? null : v256 ? (d, x, y, ww, hh) => Av1InterPredictSimd.WriteSingleV256(p0, d, Stride, x, y, ww, hh, MaxSample)
                                          : (d, x, y, ww, hh) => Av1InterPredictSimd.WriteSingleV128(p0, d, Stride, x, y, ww, hh, MaxSample),
                    (d, x, y, ww, hh) => Av1InterPredict.WriteSingleScalar(p0, d, Stride, x, y, ww, hh, MaxSample),
                    !vector ? null : v256 ? (d, x, y, ww, hh) => Av1InterPredictSimd.WriteSingleV256(p0, d, Stride, x, y, ww, hh, MaxSample)
                                          : (d, x, y, ww, hh) => Av1InterPredictSimd.WriteSingleV128(p0, d, Stride, x, y, ww, hh, MaxSample));

                // Compound (8-bit: InterPostRound 4): predictions are samples << 4, with filter overshoot.
                int[] c0 = RandomInts(rng, w * h, -1000, (MaxSample << 4) + 1000);
                int[] c1 = RandomInts(rng, w * h, -1000, (MaxSample << 4) + 1000);
                const int avgShift = 1 + 4;
                CheckWrite(rng, what + " avg", w, h,
                    (d, x, y, ww, hh) => Av1InterPredict.BlendAvgScalar(c0, c1, d, Stride, x, y, ww, hh, avgShift, MaxSample),
                    !vector ? null : v256 ? (d, x, y, ww, hh) => Av1InterPredictSimd.BlendAvgV256(c0, c1, d, Stride, x, y, ww, hh, avgShift, MaxSample)
                                          : (d, x, y, ww, hh) => Av1InterPredictSimd.BlendAvgV128(c0, c1, d, Stride, x, y, ww, hh, avgShift, MaxSample),
                    (d, x, y, ww, hh) => Av1InterPredict.BlendAvgScalar(c0, c1, d, Stride, x, y, ww, hh, avgShift, MaxSample),
                    !vector ? null : v256 ? (d, x, y, ww, hh) => Av1InterPredictSimd.BlendAvgV256(c0, c1, d, Stride, x, y, ww, hh, avgShift, MaxSample)
                                          : (d, x, y, ww, hh) => Av1InterPredictSimd.BlendAvgV128(c0, c1, d, Stride, x, y, ww, hh, avgShift, MaxSample));

                int fwd = new[] { 9, 11, 12, 13 }[trial % 4], bck = 16 - fwd;
                const int distShift = 4 + 4;
                CheckWrite(rng, what + " dist", w, h,
                    (d, x, y, ww, hh) => Av1InterPredict.BlendDistScalar(c0, c1, d, Stride, x, y, ww, hh, fwd, bck, distShift, MaxSample),
                    !vector ? null : v256 ? (d, x, y, ww, hh) => Av1InterPredictSimd.BlendDistV256(c0, c1, d, Stride, x, y, ww, hh, fwd, bck, distShift, MaxSample)
                                          : (d, x, y, ww, hh) => Av1InterPredictSimd.BlendDistV128(c0, c1, d, Stride, x, y, ww, hh, fwd, bck, distShift, MaxSample),
                    (d, x, y, ww, hh) => Av1InterPredict.BlendDistScalar(c0, c1, d, Stride, x, y, ww, hh, fwd, bck, distShift, MaxSample),
                    !vector ? null : v256 ? (d, x, y, ww, hh) => Av1InterPredictSimd.BlendDistV256(c0, c1, d, Stride, x, y, ww, hh, fwd, bck, distShift, MaxSample)
                                          : (d, x, y, ww, hh) => Av1InterPredictSimd.BlendDistV128(c0, c1, d, Stride, x, y, ww, hh, fwd, bck, distShift, MaxSample));

                if (vector)
                    continue; // the mask and OBMC blends have no vector kernels

                // Mask blend, every subsampling, compound and InterIntra (single-reference rounding, post-round 4).
                for (int sub = 0; sub < 4; sub++)
                {
                    int subX = sub & 1, subY = sub >> 1;
                    int maskW = w << subX;
                    byte[] mask = new byte[maskW * (h << subY)];
                    for (int i = 0; i < mask.Length; i++)
                        mask[i] = (byte)rng.Next(65);
                    foreach ((bool interIntra, bool wedge) in new[] { (false, false), (true, false), (true, true) })
                    {
                        int[] q0 = interIntra ? RandomInts(rng, w * h, -1000, (MaxSample << 4) + 1000) : c0;
                        CheckWrite(rng, what + $" mask sub={subX},{subY} ii={interIntra} wedge={wedge}", w, h,
                            (d, x, y, ww, hh) => Av1InterPredict.MaskBlendCore(mask, maskW, q0, c1, d, Stride, x, y, ww, hh, subX, subY, MaxSample, 4, interIntra, wedge),
                            null,
                            (d, x, y, ww, hh) => Av1InterPredict.MaskBlendCore(mask, maskW, q0, c1, d, Stride, x, y, ww, hh, subX, subY, MaxSample, 4, interIntra, wedge),
                            null);
                    }
                }

                // OBMC blend from above (mask per row) and from the left (mask per column).
                foreach (int pass in new[] { 0, 1 })
                {
                    byte[] obmcMask = Av1InterPredict.GetObmcMask(pass == 0 ? h : w);
                    if (obmcMask.Length < (pass == 0 ? h : w))
                        continue;
                    CheckWrite(rng, what + $" obmc pass={pass}", w, h,
                        (d, x, y, ww, hh) => Av1InterPredict.ObmcBlend(p0, obmcMask, pass, d, Stride, x, y, ww, hh, MaxSample),
                        null,
                        (d, x, y, ww, hh) => Av1InterPredict.ObmcBlend(p0, obmcMask, pass, d, Stride, x, y, ww, hh, MaxSample),
                        null);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Rounds1))]
    public void BlockWarp_ByteEqualsUshort_Ssse3EqualsScalar(int round1)
    {
        var rng = new Random(500 + round1);
        var (planeB, planeU) = RandomPlane(rng, Stride * Rows);
        const int lastX = Stride - 1, lastY = Rows - 1;
        Av1InterPredict.WarpFitsInt16(8, Round0).ShouldBeTrue();
        var warpInter = new int[15 * 8];
        var warpT = new short[8 * 16];
        for (int trial = 0; trial < 400; trial++)
        {
            // Shear parameters as SetupShear leaves them: multiples of 64 within its validity bounds.
            int alpha, beta, gamma, delta;
            do
            {
                alpha = rng.Next(-160, 161) * 64;
                beta = rng.Next(-90, 91) * 64;
                gamma = rng.Next(-120, 121) * 64;
                delta = rng.Next(-120, 121) * 64;
            }
            while (4 * Math.Abs(alpha) + 7 * Math.Abs(beta) >= 1 << 16 || 4 * Math.Abs(gamma) + 4 * Math.Abs(delta) >= 1 << 16);
            int w = trial % 2 == 0 ? 8 : 16, h = trial % 3 == 0 ? 8 : 16;
            int i8 = rng.Next((h >> 3)), j8 = rng.Next((w >> 3));
            int ix4 = rng.Next(7, lastX - 7 + 1);
            int iy4 = rng.Next(-10, lastY + 10); // rows clamp
            int sx4 = rng.Next(1 << 16), sy4 = rng.Next(1 << 16);
            string what = $"r1={round1} trial={trial} a={alpha} b={beta} g={gamma} d={delta}";

            var expected = new int[w * h];
            Av1InterPredict.BlockWarpScalar(planeU, Stride, lastX, lastY, ix4, sx4, iy4, sy4, alpha, beta, gamma, delta, i8, j8, w, h, Round0, round1, warpInter, expected);
            var scalarB = new int[w * h];
            Av1InterPredict.BlockWarpScalar(planeB, Stride, lastX, lastY, ix4, sx4, iy4, sy4, alpha, beta, gamma, delta, i8, j8, w, h, Round0, round1, warpInter, scalarB);
            scalarB.ShouldBe(expected, what + " scalar byte");

            if (Ssse3.IsSupported)
            {
                var vecB = new int[w * h];
                Av1InterPredict.BlockWarpSsse3(planeB, Stride, lastY, ix4, sx4, iy4, sy4, alpha, beta, gamma, delta, i8, j8, w, h, Round0, round1, warpT, vecB);
                vecB.ShouldBe(expected, what + " SSSE3 byte");
                var vecU = new int[w * h];
                Av1InterPredict.BlockWarpSsse3(planeU, Stride, lastY, ix4, sx4, iy4, sy4, alpha, beta, gamma, delta, i8, j8, w, h, Round0, round1, warpT, vecU);
                vecU.ShouldBe(expected, what + " SSSE3 ushort");
            }
        }
    }
}
