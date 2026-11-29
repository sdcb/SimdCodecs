using System.Runtime.Intrinsics;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The AV1 intra predictors are generic over the plane's sample type (byte for 8-bit sequences, ushort above): on the
/// same 8-bit planes and edges the byte instantiation must give exactly the ushort one's samples, for every mode the
/// entry point dispatches to, and the byte vector kernels must equal their byte scalar twins.
/// </summary>
public sealed class AvifPixelIntraTests
{
    private const int BitDepth = 8;

    private static byte[] RandomPlane(Random rng, int length)
    {
        var p = new byte[length];
        rng.NextBytes(p);
        return p;
    }

    private static ushort[] Widen(byte[] src) => Array.ConvertAll(src, b => (ushort)b);

    private static void ShouldMatch(byte[] actual, ushort[] expected, string what)
    {
        actual.Length.ShouldBe(expected.Length, what);
        for (int i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected[i])
                throw new ShouldAssertException($"{what}: sample {i} is {actual[i]} as byte, {expected[i]} as ushort");
        }
    }

    [Fact]
    public void PredictIntra_ByteEqualsUshort()
    {
        var rng = new Random(4100);
        const int x = 16, y = 8, stride = 16 + 128 + 16, rows = 8 + 128 + 8;
        int[] modes =
        [
            Av1Constants.DcPred, Av1Constants.VPred, Av1Constants.HPred, Av1Constants.D45Pred, Av1Constants.D135Pred,
            Av1Constants.D113Pred, Av1Constants.D157Pred, Av1Constants.D203Pred, Av1Constants.D67Pred,
            Av1Constants.SmoothPred, Av1Constants.SmoothVPred, Av1Constants.SmoothHPred, Av1Constants.PaethPred,
        ];
        int cases = 0;
        for (int log2W = 2; log2W <= 6; log2W++)
        {
            for (int log2H = 2; log2H <= 6; log2H++)
            {
                int w = 1 << log2W, h = 1 << log2H;
                foreach (int mode in modes)
                {
                    bool directional = mode is >= Av1Constants.VPred and <= Av1Constants.D67Pred;
                    for (int angleDelta = directional ? -3 : 0; angleDelta <= (directional ? 3 : 0); angleDelta++)
                    {
                        for (int trial = 0; trial < 4; trial++)
                        {
                            int flags = rng.Next(16);
                            bool haveLeft = (flags & 1) != 0, haveAbove = (flags & 2) != 0;
                            bool haveAboveRight = (flags & 4) != 0, haveBelowLeft = (flags & 8) != 0;
                            bool edgeFilter = rng.Next(4) != 0, smoothType = rng.Next(2) != 0;
                            // Half the trials clamp the edges at the frame's right or bottom border.
                            int maxX = trial % 2 == 0 ? stride - 1 : x + rng.Next(w);
                            int maxY = trial % 2 == 0 ? rows - 1 : y + rng.Next(h);
                            Run(mode, angleDelta, useFilterIntra: false, filterIntraMode: 0);

                            void Run(int m, int delta, bool useFilterIntra, int filterIntraMode)
                            {
                                byte[] bytes = RandomPlane(rng, stride * rows);
                                ushort[] shorts = Widen(bytes);
                                Av1IntraPred.PredictIntra(bytes, stride, BitDepth, edgeFilter, 0, x, y, haveLeft, haveAbove,
                                    haveAboveRight, haveBelowLeft, m, delta, useFilterIntra, filterIntraMode, smoothType,
                                    log2W, log2H, maxX, maxY);
                                Av1IntraPred.PredictIntra(shorts, stride, BitDepth, edgeFilter, 0, x, y, haveLeft, haveAbove,
                                    haveAboveRight, haveBelowLeft, m, delta, useFilterIntra, filterIntraMode, smoothType,
                                    log2W, log2H, maxX, maxY);
                                ShouldMatch(bytes, shorts, $"{w}x{h} mode={m} delta={delta} filterIntra={(useFilterIntra ? filterIntraMode : -1)} flags={flags} edge={edgeFilter} smooth={smoothType} max=({maxX},{maxY})");
                                cases++;
                            }

                            if (mode == Av1Constants.DcPred && angleDelta == 0 && w <= 32 && h <= 32)
                            {
                                for (int fm = 0; fm < 5; fm++)
                                    Run(Av1Constants.DcPred, 0, useFilterIntra: true, filterIntraMode: fm);
                            }
                        }
                    }
                }
            }
        }
        cases.ShouldBeGreaterThan(5000);
    }

    [Fact]
    public void Paeth_ByteEqualsUshort_And_VectorEqualsScalar()
    {
        var rng = new Random(4200);
        const int stride = 80;
        var above = new int[260];
        var left = new int[260];
        foreach (int w in new[] { 4, 8, 16, 32, 64 })
        {
            foreach (int h in new[] { 4, 8, 16, 32, 64 })
            {
                for (int i = 0; i < 260; i++)
                {
                    above[i] = rng.Next(256);
                    left[i] = rng.Next(256);
                }
                byte[] plane = RandomPlane(rng, stride * 70);
                var scalar16 = Widen(plane);
                Av1IntraPred.PredictPaethScalar(scalar16, stride, 3, 2, w, h, above, left, 2);
                var scalar8 = (byte[])plane.Clone();
                Av1IntraPred.PredictPaethScalar(scalar8, stride, 3, 2, w, h, above, left, 2);
                ShouldMatch(scalar8, scalar16, $"scalar {w}x{h}");
                if (!Vector128.IsHardwareAccelerated)
                    continue;
                var vector8 = (byte[])plane.Clone();
                Av1IntraPred.PredictPaethVector(vector8, stride, 3, 2, w, h, above, left, 2);
                vector8.ShouldBe(scalar8, $"vector {w}x{h}");
                var vector16 = Widen(plane);
                Av1IntraPred.PredictPaethVector(vector16, stride, 3, 2, w, h, above, left, 2);
                vector16.ShouldBe(scalar16, $"ushort vector {w}x{h}");
            }
        }
    }

    [Fact]
    public void ChromaFromLuma_ByteEqualsUshort_And_VectorEqualsScalar()
    {
        var rng = new Random(4300);
        const int yStride = 160, cStride = 80;
        foreach ((int subX, int subY) in new[] { (1, 1), (1, 0), (0, 0) })
        {
            for (int txSz = 0; txSz < Av1Constants.TxWidthLog2.Length; txSz++)
            {
                int w = Av1Constants.TxWidth[txSz], h = Av1Constants.TxHeight[txSz];
                if (w > 32 || h > 32)
                    continue; // CfL blocks are at most 32x32
                for (int trial = 0; trial < 4; trial++)
                {
                    byte[] yBuf = RandomPlane(rng, yStride * 80);
                    byte[] cBuf = RandomPlane(rng, cStride * 40);
                    int startX = rng.Next(4) * 4, startY = rng.Next(2) * 4;
                    int maxLumaW = trial % 2 == 0 ? (startX + w) << subX : ((startX + rng.Next(1, w + 1)) << subX);
                    int maxLumaH = trial % 2 == 0 ? (startY + h) << subY : ((startY + rng.Next(1, h + 1)) << subY);
                    int alpha = rng.Next(-16 * 8, 16 * 8 + 1);
                    string what = $"sub=({subX},{subY}) tx={txSz} trial={trial}";
                    ushort[] yBuf16 = Widen(yBuf);

                    var scalar16 = Widen(cBuf);
                    Av1IntraPred.PredictChromaFromLumaScalar(yBuf16, yStride, scalar16, cStride, BitDepth, subX, subY, startX, startY, txSz, alpha, maxLumaW, maxLumaH);
                    var scalar8 = (byte[])cBuf.Clone();
                    Av1IntraPred.PredictChromaFromLumaScalar(yBuf, yStride, scalar8, cStride, BitDepth, subX, subY, startX, startY, txSz, alpha, maxLumaW, maxLumaH);
                    ShouldMatch(scalar8, scalar16, "scalar " + what);

                    var dispatched8 = (byte[])cBuf.Clone();
                    Av1IntraPred.PredictChromaFromLuma(yBuf, yStride, dispatched8, cStride, BitDepth, subX, subY, startX, startY, txSz, alpha, maxLumaW, maxLumaH);
                    dispatched8.ShouldBe(scalar8, "dispatched " + what);

                    if (!Vector128.IsHardwareAccelerated)
                        continue;
                    var vector8 = (byte[])cBuf.Clone();
                    Av1IntraPred.PredictChromaFromLumaVector(yBuf, yStride, vector8, cStride, BitDepth, subX, subY, startX, startY, txSz, alpha, maxLumaW, maxLumaH);
                    vector8.ShouldBe(scalar8, "vector " + what);
                    var vector16 = Widen(cBuf);
                    Av1IntraPred.PredictChromaFromLumaVector(yBuf16, yStride, vector16, cStride, BitDepth, subX, subY, startX, startY, txSz, alpha, maxLumaW, maxLumaH);
                    vector16.ShouldBe(scalar16, "ushort vector " + what);
                }
            }
        }
    }

    [Fact]
    public void Palette_ByteEqualsUshort()
    {
        var rng = new Random(4400);
        const int stride = 96, mapStride = 64;
        for (int txSz = 0; txSz < Av1Constants.TxWidthLog2.Length; txSz++)
        {
            int w = Av1Constants.TxWidth[txSz], h = Av1Constants.TxHeight[txSz];
            if (w > 64 || h > 64)
                continue;
            int[] palette = new int[8];
            for (int i = 0; i < palette.Length; i++)
                palette[i] = rng.Next(256);
            var colorMap = new byte[mapStride * 64];
            for (int i = 0; i < colorMap.Length; i++)
                colorMap[i] = (byte)rng.Next(palette.Length);
            int txRelX4 = (64 - w) / 4 == 0 ? 0 : rng.Next((64 - w) / 4 + 1), txRelY4 = (64 - h) / 4 == 0 ? 0 : rng.Next((64 - h) / 4 + 1);
            byte[] bytes = RandomPlane(rng, stride * 80);
            ushort[] shorts = Widen(bytes);
            Av1IntraPred.PredictPalette(bytes, stride, 8, 4, txRelX4, txRelY4, txSz, palette, colorMap, mapStride);
            Av1IntraPred.PredictPalette(shorts, stride, 8, 4, txRelX4, txRelY4, txSz, palette, colorMap, mapStride);
            ShouldMatch(bytes, shorts, $"tx={txSz}");
        }
    }
}
