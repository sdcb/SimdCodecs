using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The AV1 inverse transform's plane writes over byte samples (8-bit planes) against the same writes over ushort
/// samples holding the same values: <see cref="Av1Transform.Reconstruct{T}"/> for every transform size and kind, with
/// and without flips, lossless and DC-only; and each byte kernel (column pass + add, DC-only add) against its scalar
/// twin, on every vector tier this machine has.
/// </summary>
public sealed class AvifPixelTransformTests
{
    private const int MaxSample = 255;

    /// <summary>The transform types whose 1D kinds the size allows: ADST up to 16, identity up to 32, DCT always.</summary>
    private static IEnumerable<int> TxTypesFor(int w, int h)
    {
        for (int txType = 0; txType < Av1Constants.TxTypes; txType++)
        {
            bool rowAdst = txType is Av1Constants.DctAdst or Av1Constants.AdstAdst or Av1Constants.DctFlipAdst or Av1Constants.FlipAdstFlipAdst
                or Av1Constants.AdstFlipAdst or Av1Constants.FlipAdstAdst or Av1Constants.HAdst or Av1Constants.HFlipAdst;
            bool rowIdtx = txType is Av1Constants.Idtx or Av1Constants.VDct or Av1Constants.VAdst or Av1Constants.VFlipAdst;
            bool colAdst = txType is Av1Constants.AdstDct or Av1Constants.AdstAdst or Av1Constants.FlipAdstDct or Av1Constants.FlipAdstFlipAdst
                or Av1Constants.AdstFlipAdst or Av1Constants.FlipAdstAdst or Av1Constants.VAdst or Av1Constants.VFlipAdst;
            bool colIdtx = txType is Av1Constants.Idtx or Av1Constants.HDct or Av1Constants.HAdst or Av1Constants.HFlipAdst;
            if ((rowAdst && w > 16) || (rowIdtx && w > 32) || (colAdst && h > 16) || (colIdtx && h > 32))
                continue;
            yield return txType;
        }
    }

    private static byte[] RandomPlane(Random rng, int length)
    {
        var plane = new byte[length];
        rng.NextBytes(plane);
        return plane;
    }

    private static ushort[] Widen(byte[] plane) => Array.ConvertAll(plane, b => (ushort)b);

    private static void ShouldMatch(byte[] actual, ushort[] expected, string what)
    {
        actual.Length.ShouldBe(expected.Length, what);
        for (int i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected[i])
                throw new ShouldAssertException($"{what}: sample {i} is {actual[i]} on the byte plane, {expected[i]} on the ushort plane");
        }
    }

    [Fact]
    public void Reconstruct_BytePlaneEqualsUshortPlane()
    {
        var rng = new Random(8);
        var fh = new Av1FrameHeader(); // base_q_idx 0, no segmentation, no quantizer matrices: dcQ = acQ = 4
        int dqMax = (1 << 15) - 1;
        for (int txSz = 0; txSz < Av1Constants.TxSizesAll; txSz++)
        {
            int w = 1 << Av1Constants.TxWidthLog2[txSz], h = 1 << Av1Constants.TxHeightLog2[txSz];
            int tw = Math.Min(32, w), th = Math.Min(32, h);
            int stride = w + 24, x = 9, y = 5;
            int planeLen = stride * (y + h + 3);
            var losslessModes = txSz == Av1Constants.Tx4x4 ? new[] { false, true } : new[] { false };
            foreach (bool lossless in losslessModes)
            {
                fh.LosslessArray[0] = lossless;
                foreach (int txType in lossless ? new[] { Av1Constants.DctDct } : TxTypesFor(w, h))
                {
                    for (int trial = 0; trial < 6; trial++)
                    {
                        // Trial 0 is DC-only (the constant add for DCT_DCT); the rest fill a random number of rows,
                        // with full-range coefficients (heavy clipping at 0 and 255) or small ones.
                        int eob = trial == 0 ? 1 : tw * th;
                        var quant = new int[tw * th];
                        int rows = trial == 0 ? 0 : trial == 1 ? th : rng.Next(1, th + 1);
                        int range = trial is 1 or 2 ? dqMax / 4 : trial == 3 ? 64 : 8;
                        if (trial == 0)
                            quant[0] = rng.Next(-600, 601) | 1;
                        for (int i = 0; i < rows * tw; i++)
                            quant[i] = rng.Next(0, 3) == 0 ? 0 : rng.Next(-range, range + 1);
                        if (trial != 0 && quant.All(c => c == 0))
                            quant[0] = 5;

                        byte[] bytePlane = RandomPlane(rng, planeLen);
                        ushort[] ushortPlane = Widen(bytePlane);
                        Av1Transform.Reconstruct(fh, 8, 0, 0, 0, txSz, txType, quant, eob,
                            bytePlane, stride, x, y, new int[1024], new int[4096]);
                        Av1Transform.Reconstruct(fh, 8, 0, 0, 0, txSz, txType, quant, eob,
                            ushortPlane, stride, x, y, new int[1024], new int[4096]);
                        ShouldMatch(bytePlane, ushortPlane, $"{w}x{h} txType={txType} lossless={lossless} trial={trial}");
                    }
                }
            }
        }
        fh.LosslessArray[0] = false;
    }

    [Fact]
    public void ColPassAndAdd_ByteVectorEqualsScalar_AndUshort()
    {
        var rng = new Random(80);
        int colClampRange = 16, colMin = -(1 << 15), colMax = (1 << 15) - 1;
        for (int log2W = 2; log2W <= 6; log2W++)
        {
            for (int log2H = Math.Max(2, log2W - 2); log2H <= Math.Min(6, log2W + 2); log2H++)
            {
                int w = 1 << log2W, h = 1 << log2H;
                int stride = w + 12, x = 4, y = 3;
                int planeLen = stride * (y + h + 2);
                var kinds = new List<int> { Av1Transform.KindDct };
                if (log2H <= 4) kinds.Add(Av1Transform.KindAdst);
                if (log2H <= 5) kinds.Add(Av1Transform.KindIdtx);
                if (log2W == 2 && log2H == 2) kinds.Add(Av1Transform.KindWht);
                foreach (int kind in kinds)
                {
                    int colShift = kind == Av1Transform.KindWht ? 0 : 4;
                    foreach ((bool flipUd, bool flipLr) in new[] { (false, false), (true, false), (false, true), (true, true) })
                    {
                        for (int trial = 0; trial < 3; trial++)
                        {
                            int range = trial == 0 ? colMax : trial == 1 ? 1 << 10 : 1 << 6;
                            var residual = new int[w * h];
                            for (int i = 0; i < residual.Length; i++)
                                residual[i] = Math.Clamp(rng.Next(-range - 1, range + 1), colMin, colMax);
                            byte[] pred = RandomPlane(rng, planeLen);
                            string what = $"{w}x{h} kind={kind} flipUd={flipUd} flipLr={flipLr} trial={trial}";

                            byte[] expected = (byte[])pred.Clone();
                            Av1Transform.ColPassAndAddScalar((int[])residual.Clone(), expected, stride, x, y, w, h, kind, log2H, colShift, colClampRange, flipUd, flipLr, MaxSample);

                            ushort[] wide = Widen(pred);
                            Av1Transform.ColPassAndAddScalar((int[])residual.Clone(), wide, stride, x, y, w, h, kind, log2H, colShift, colClampRange, flipUd, flipLr, MaxSample);
                            ShouldMatch(expected, wide, what + " scalar");

                            if (Vector128.IsHardwareAccelerated)
                            {
                                byte[] v128 = (byte[])pred.Clone();
                                Av1TransformSimd.ColPassAndAddV128((int[])residual.Clone(), v128, stride, x, y, w, h, kind, log2H, colShift, colClampRange, flipUd, flipLr, MaxSample);
                                v128.ShouldBe(expected, what + " V128");
                                ushort[] v128w = Widen(pred);
                                Av1TransformSimd.ColPassAndAddV128((int[])residual.Clone(), v128w, stride, x, y, w, h, kind, log2H, colShift, colClampRange, flipUd, flipLr, MaxSample);
                                ShouldMatch(expected, v128w, what + " V128 ushort");
                            }
                            if (Avx2.IsSupported && w >= 8)
                            {
                                byte[] v256 = (byte[])pred.Clone();
                                Av1TransformSimd.ColPassAndAddV256((int[])residual.Clone(), v256, stride, x, y, w, h, kind, log2H, colShift, colClampRange, flipUd, flipLr, MaxSample);
                                v256.ShouldBe(expected, what + " V256");
                                ushort[] v256w = Widen(pred);
                                Av1TransformSimd.ColPassAndAddV256((int[])residual.Clone(), v256w, stride, x, y, w, h, kind, log2H, colShift, colClampRange, flipUd, flipLr, MaxSample);
                                ShouldMatch(expected, v256w, what + " V256 ushort");
                            }
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void AddConstantResidual_ByteVectorEqualsScalar_AndUshort()
    {
        var rng = new Random(81);
        foreach (int w in new[] { 4, 8, 16, 32, 64 })
        {
            foreach (int h in new[] { 4, 8, 16, 32, 64 })
            {
                if (w > 4 * h || h > 4 * w)
                    continue;
                int stride = w + 20, x = 7, y = 2;
                int planeLen = stride * (y + h + 1);
                foreach (int res in new[] { -300, -255, -40, -1, 1, 3, 100, 255, 400, rng.Next(-1000, 1001) })
                {
                    byte[] pred = RandomPlane(rng, planeLen);
                    string what = $"{w}x{h} res={res}";

                    byte[] expected = (byte[])pred.Clone();
                    Av1Transform.AddConstantResidualScalar(expected, stride, x, y, w, h, res, MaxSample);
                    ushort[] wide = Widen(pred);
                    Av1Transform.AddConstantResidualScalar(wide, stride, x, y, w, h, res, MaxSample);
                    ShouldMatch(expected, wide, what + " scalar");

                    if (Vector128.IsHardwareAccelerated)
                    {
                        byte[] v128 = (byte[])pred.Clone();
                        Av1TransformSimd.AddConstantResidualV128(v128, stride, x, y, w, h, res, MaxSample);
                        v128.ShouldBe(expected, what + " V128");
                        ushort[] v128w = Widen(pred);
                        Av1TransformSimd.AddConstantResidualV128(v128w, stride, x, y, w, h, res, MaxSample);
                        ShouldMatch(expected, v128w, what + " V128 ushort");
                    }
                    if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
                    {
                        byte[] v256 = (byte[])pred.Clone();
                        Av1TransformSimd.AddConstantResidualV256(v256, stride, x, y, w, h, res, MaxSample);
                        v256.ShouldBe(expected, what + " V256");
                        ushort[] v256w = Widen(pred);
                        Av1TransformSimd.AddConstantResidualV256(v256w, stride, x, y, w, h, res, MaxSample);
                        ShouldMatch(expected, v256w, what + " V256 ushort");
                    }
                }
            }
        }
    }
}
