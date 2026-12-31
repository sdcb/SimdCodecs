using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// The arithmetic of one tier of the encoder's float kernels. Each kernel is written once over <typeparamref name="V"/>
/// and instantiated for float, Vector128 and Vector256. Only additions, subtractions and multiplications are used,
/// never fused, so an element's result does not depend on how many lanes it was computed in.
/// </summary>
internal interface IFloatLanes<V> where V : unmanaged
{
    static abstract int Count { get; }
    static abstract V Add(V a, V b);
    static abstract V Sub(V a, V b);
    static abstract V Mul(V a, float c);
    static abstract V Abs(V a);
    static abstract unsafe V Load(float* p);
    static abstract unsafe void Store(float* p, V v);
    /// <summary>The sum of the lanes, which the callers keep exact (integers below 2^24).</summary>
    static abstract double Sum(V v);
}

internal readonly struct Lanes1 : IFloatLanes<float>
{
    public static int Count => 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float Add(float a, float b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float Sub(float a, float b) => a - b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float Mul(float a, float c) => a * c;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float Abs(float a) => MathF.Abs(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static unsafe float Load(float* p) => *p;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static unsafe void Store(float* p, float v) => *p = v;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Sum(float v) => v;
}

internal readonly struct Lanes4 : IFloatLanes<Vector128<float>>
{
    public static int Count => 4;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<float> Add(Vector128<float> a, Vector128<float> b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<float> Sub(Vector128<float> a, Vector128<float> b) => a - b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<float> Mul(Vector128<float> a, float c) => a * Vector128.Create(c);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<float> Abs(Vector128<float> a) => Vector128.Abs(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static unsafe Vector128<float> Load(float* p) => Vector128.Load(p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static unsafe void Store(float* p, Vector128<float> v) => v.Store(p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Sum(Vector128<float> v) => Vector128.Sum(v);
}

internal readonly struct Lanes8 : IFloatLanes<Vector256<float>>
{
    public static int Count => 8;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<float> Add(Vector256<float> a, Vector256<float> b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<float> Sub(Vector256<float> a, Vector256<float> b) => a - b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<float> Mul(Vector256<float> a, float c) => a * Vector256.Create(c);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<float> Abs(Vector256<float> a) => Vector256.Abs(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static unsafe Vector256<float> Load(float* p) => Vector256.Load(p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static unsafe void Store(float* p, Vector256<float> v) => v.Store(p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Sum(Vector256<float> v) => Vector256.Sum(v);
}

/// <summary>
/// The encoder's forward transforms: orthonormal DCT-II, ADST (DST-VII for 4 points, DST-IV for 8 and 16) and identity,
/// scaled to the coefficients that §7.13's inverse transforms take (8 times orthonormal up to 32x16's area class, 4 and
/// 2 times for the larger sizes, whose dequantizer divides by 2 and 4), and the exact inverse of the lossless WHT.
/// </summary>
internal static unsafe class Av1ForwardTransform
{
    /// <summary>The largest vector tier in use; lowered by the tests to compare tiers in one process.</summary>
    internal static int MaxLanes = Avx2.IsSupported ? 8 : Vector128.IsHardwareAccelerated ? 4 : 1;

    // Lee's decomposition halves a DCT-II of n points by the factors 1 / (2 cos((2i + 1) pi / 2n)); s_secant[log2 n].
    private static readonly float[][] s_secant = BuildSecants();
    // DCT-IV through DCT-II: factors 2 cos((2i + 1) pi / 4n) for n = 8 and 16; s_dct4[log2 n].
    private static readonly float[][] s_dct4 = BuildDct4();
    private static readonly float[] s_sin9 = [.. Enumerable.Range(0, 5).Select(i => (float)(2.0 / 3 * Math.Sin(Math.PI * i / 9)))];

    private static float[][] BuildSecants()
    {
        var t = new float[7][];
        for (int log = 0; log < t.Length; log++)
        {
            int n = 1 << log;
            t[log] = new float[Math.Max(1, n / 2)];
            for (int i = 0; i < n / 2; i++)
                t[log][i] = (float)(0.5 / Math.Cos((2 * i + 1) * Math.PI / (2 * n)));
        }
        return t;
    }

    private static float[][] BuildDct4()
    {
        var t = new float[5][];
        for (int log = 0; log < t.Length; log++)
        {
            int n = 1 << log;
            t[log] = new float[n];
            for (int i = 0; i < n; i++)
                t[log][i] = (float)(2 * Math.Cos((2 * i + 1) * Math.PI / (4 * n)));
        }
        return t;
    }

    /// <summary>The scale of the coefficients over an orthonormal transform's.</summary>
    internal static float CoefficientScale(int txSz) => txSz switch
    {
        Av1Constants.Tx32x32 or Av1Constants.Tx16x32 or Av1Constants.Tx32x16 or Av1Constants.Tx16x64 or Av1Constants.Tx64x16 => 4,
        Av1Constants.Tx64x64 or Av1Constants.Tx32x64 or Av1Constants.Tx64x32 => 2,
        _ => 8,
    };

    /// <summary>
    /// Transforms a w x h residual (rows packed) into <paramref name="coef"/>: min(w, 32) x min(h, 32) coefficients,
    /// rows packed, vertical frequency down. <paramref name="residual"/> and <paramref name="coef"/> hold w * h floats.
    /// </summary>
    internal static void Forward(float[] residual, float[] coef, int txSz, int txType)
    {
        int w = Av1Constants.TxWidth[txSz], h = Av1Constants.TxHeight[txSz];
        if (residual.Length < w * h || coef.Length < w * h)
            throw new ArgumentException("The transform buffers are too small.");
        fixed (float* src = residual, dst = coef)
        {
            float* tmp = stackalloc float[64 * 64];
            int rowKind = Av1Transform.GetRowTransformKind(txType, false), colKind = Av1Transform.GetColTransformKind(txType, false);
            bool flipUd = txType is Av1Constants.FlipAdstDct or Av1Constants.FlipAdstAdst or Av1Constants.VFlipAdst or Av1Constants.FlipAdstFlipAdst;
            bool flipLr = txType is Av1Constants.DctFlipAdst or Av1Constants.AdstFlipAdst or Av1Constants.HFlipAdst or Av1Constants.FlipAdstFlipAdst;
            int cw = Math.Min(w, 32), ch = Math.Min(h, 32);

            // Down the columns, then (transposed) along the rows, then back to rows packed.
            float scale = CoefficientScale(txSz) * Norm(colKind, h) * Norm(rowKind, w);
            Pass(src, dst, w, h, ch, colKind, flipUd, 1f);
            Transpose(dst, tmp, w, ch);
            Pass(tmp, dst, ch, w, cw, rowKind, flipLr, scale);
            Transpose(dst, tmp, ch, cw);
            Unsafe.CopyBlockUnaligned(dst, tmp, (uint)(cw * ch * sizeof(float)));
        }
    }

    private static float Norm(int kind, int n) => kind == Av1Transform.KindIdtx || (kind == Av1Transform.KindAdst && n == 4) ? 1f : MathF.Sqrt(2f / n);

    /// <summary>Transforms <paramref name="count"/> columns of <paramref name="n"/> values, keeping <paramref name="keep"/> outputs.</summary>
    private static void Pass(float* src, float* dst, int count, int n, int keep, int kind, bool flip, float scale)
    {
        if (MaxLanes == 8 && count >= 8)
            Pass<Lanes8, Vector256<float>>(src, dst, count, n, keep, kind, flip, scale);
        else if (MaxLanes >= 4)
            Pass<Lanes4, Vector128<float>>(src, dst, count, n, keep, kind, flip, scale);
        else
            Pass<Lanes1, float>(src, dst, count, n, keep, kind, flip, scale);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private static void Pass<L, V>(float* src, float* dst, int count, int n, int keep, int kind, bool flip, float scale)
        where L : struct, IFloatLanes<V> where V : unmanaged
    {
        // Range: count is a multiple of the lane count (a transform side is at least 4, and 8 lanes are used from 8), so
        // the loads end at (n - 1) * count + count = n * count, the size of src, and the stores at keep * count <= that.
        V* x = stackalloc V[64];
        V* t = stackalloc V[64];
        int log = Av1Constants.FloorLog2(n);
        for (int c = 0; c < count; c += L.Count)
        {
            for (int i = 0; i < n; i++)
                x[i] = L.Load(src + (flip ? n - 1 - i : i) * count + c);
            if (kind == Av1Transform.KindDct)
            {
                Dct<L, V>(x, t, log);
                x[0] = L.Mul(x[0], 0.70710678f);
            }
            else if (kind == Av1Transform.KindAdst)
            {
                if (n == 4) Adst4<L, V>(x);
                else Adst<L, V>(x, t, log);
            }
            for (int i = 0; i < keep; i++)
                L.Store(dst + i * count + c, scale == 1f ? x[i] : L.Mul(x[i], scale));
        }
    }

    /// <summary>X[k] = sum of x[i] cos((2i + 1) k pi / 2n), in place (Lee 1984); t is scratch.</summary>
    private static void Dct<L, V>(V* x, V* t, int log) where L : struct, IFloatLanes<V> where V : unmanaged
    {
        if (log == 2)
        {
            V s0 = L.Add(x[0], x[3]), s1 = L.Add(x[1], x[2]), d0 = L.Sub(x[0], x[3]), d1 = L.Sub(x[1], x[2]);
            x[0] = L.Add(s0, s1);
            x[2] = L.Mul(L.Sub(s0, s1), 0.70710678f);
            x[1] = L.Add(L.Mul(d0, 0.92387953f), L.Mul(d1, 0.38268343f));
            x[3] = L.Sub(L.Mul(d0, 0.38268343f), L.Mul(d1, 0.92387953f));
            return;
        }
        int n = 1 << log, half = n >> 1;
        fixed (float* sec = s_secant[log])
        {
            for (int i = 0; i < half; i++)
            {
                V a = x[i], b = x[n - 1 - i];
                t[i] = L.Add(a, b);
                t[half + i] = L.Mul(L.Sub(a, b), sec[i]);
            }
        }
        Dct<L, V>(t, x, log - 1);
        Dct<L, V>(t + half, x + half, log - 1);
        for (int i = 0; i < half - 1; i++)
        {
            x[2 * i] = t[i];
            x[2 * i + 1] = L.Add(t[half + i], t[half + i + 1]);
        }
        x[n - 2] = t[half - 1];
        x[n - 1] = t[n - 1];
    }

    /// <summary>
    /// X[k] = sum of x[i] sin((2i + 1)(2k + 1) pi / 4n), in place: the DCT-IV of the reversed input with every second sign
    /// flipped, the DCT-IV being a scaled DCT-II whose neighbouring outputs add up.
    /// </summary>
    private static void Adst<L, V>(V* x, V* t, int log) where L : struct, IFloatLanes<V> where V : unmanaged
    {
        int n = 1 << log;
        V* y = stackalloc V[16];
        fixed (float* cos = s_dct4[log])
        {
            for (int i = 0; i < n; i++)
                y[i] = L.Mul(x[n - 1 - i], cos[i]);
        }
        Dct<L, V>(y, t, log);
        V z = L.Mul(y[0], 0.5f);
        x[0] = z;
        for (int k = 1; k < n; k++)
        {
            z = L.Sub(y[k], z);
            x[k] = (k & 1) != 0 ? L.Mul(z, -1f) : z;
        }
    }

    private static void Adst4<L, V>(V* x) where L : struct, IFloatLanes<V> where V : unmanaged
    {
        // sin((i + 1)(2k + 1) pi / 9), folded to sin(j pi / 9) for j = 1 .. 4.
        float s1 = s_sin9[1], s2 = s_sin9[2], s3 = s_sin9[3], s4 = s_sin9[4];
        V a = x[0], b = x[1], c = x[2], d = x[3];
        x[0] = L.Add(L.Add(L.Mul(a, s1), L.Mul(b, s2)), L.Add(L.Mul(c, s3), L.Mul(d, s4)));
        x[1] = L.Sub(L.Mul(L.Add(a, b), s3), L.Mul(d, s3));
        x[2] = L.Add(L.Sub(L.Mul(a, s4), L.Mul(b, s1)), L.Sub(L.Mul(d, s2), L.Mul(c, s3)));
        x[3] = L.Add(L.Sub(L.Mul(a, s2), L.Mul(b, s4)), L.Sub(L.Mul(c, s3), L.Mul(d, s1)));
    }

    /// <summary>dst[x * h + y] = src[y * w + x].</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void Transpose(float* src, float* dst, int w, int h)
    {
        if (MaxLanes == 8 && w >= 8 && h >= 8)
        {
            for (int y = 0; y < h; y += 8)
            {
                for (int x = 0; x < w; x += 8)
                {
                    float* s = src + y * w + x;
                    Vector256<float> r0 = Vector256.Load(s), r1 = Vector256.Load(s + w), r2 = Vector256.Load(s + 2 * w), r3 = Vector256.Load(s + 3 * w);
                    Vector256<float> r4 = Vector256.Load(s + 4 * w), r5 = Vector256.Load(s + 5 * w), r6 = Vector256.Load(s + 6 * w), r7 = Vector256.Load(s + 7 * w);
                    Vector256<float> t0 = Avx.UnpackLow(r0, r1), t1 = Avx.UnpackHigh(r0, r1), t2 = Avx.UnpackLow(r2, r3), t3 = Avx.UnpackHigh(r2, r3);
                    Vector256<float> t4 = Avx.UnpackLow(r4, r5), t5 = Avx.UnpackHigh(r4, r5), t6 = Avx.UnpackLow(r6, r7), t7 = Avx.UnpackHigh(r6, r7);
                    Vector256<float> u0 = Avx.Shuffle(t0, t2, 0x44), u1 = Avx.Shuffle(t0, t2, 0xEE), u2 = Avx.Shuffle(t1, t3, 0x44), u3 = Avx.Shuffle(t1, t3, 0xEE);
                    Vector256<float> u4 = Avx.Shuffle(t4, t6, 0x44), u5 = Avx.Shuffle(t4, t6, 0xEE), u6 = Avx.Shuffle(t5, t7, 0x44), u7 = Avx.Shuffle(t5, t7, 0xEE);
                    float* d = dst + x * h + y;
                    Avx.Permute2x128(u0, u4, 0x20).Store(d);
                    Avx.Permute2x128(u1, u5, 0x20).Store(d + h);
                    Avx.Permute2x128(u2, u6, 0x20).Store(d + 2 * h);
                    Avx.Permute2x128(u3, u7, 0x20).Store(d + 3 * h);
                    Avx.Permute2x128(u0, u4, 0x31).Store(d + 4 * h);
                    Avx.Permute2x128(u1, u5, 0x31).Store(d + 5 * h);
                    Avx.Permute2x128(u2, u6, 0x31).Store(d + 6 * h);
                    Avx.Permute2x128(u3, u7, 0x31).Store(d + 7 * h);
                }
            }
            return;
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
                dst[x * h + y] = src[y * w + x];
        }
    }

    /// <summary>The lossless transform: the exact inverse of §7.13.2.10's WHT over both passes.</summary>
    internal static void ForwardWht(ReadOnlySpan<int> residual, Span<int> coef)
    {
        Span<int> t = stackalloc int[16];
        for (int x = 0; x < 4; x++)
        {
            Wht(residual[x], residual[4 + x], residual[8 + x], residual[12 + x], out t[x], out t[4 + x], out t[8 + x], out t[12 + x]);
        }
        for (int y = 0; y < 16; y += 4)
            Wht(t[y], t[y + 1], t[y + 2], t[y + 3], out coef[y], out coef[y + 1], out coef[y + 2], out coef[y + 3]);
    }

    private static void Wht(int o0, int o1, int o2, int o3, out int t0, out int t1, out int t2, out int t3)
    {
        int a = o0 + o1;
        int d = o3 - o2;
        int e = (a - d) >> 1;
        int b = e - o1;
        int c = e - o2;
        t0 = a - c;
        t1 = c;
        t2 = d + b;
        t3 = b;
    }

    /// <summary>
    /// Quantizes <paramref name="n"/> coefficients (a multiple of 4) toward zero after adding <paramref name="round"/>
    /// steps; index 0 is the DC, with its own step. Returns whether any level is nonzero.
    /// </summary>
    internal static bool Quantize(float[] coef, int[] level, int n, float dcInverse, float acInverse, float round)
    {
        if (coef.Length < n || level.Length < n || (n & 3) != 0)
            throw new ArgumentException("The quantizer buffers are too small.");
        fixed (float* c = coef)
        fixed (int* l = level)
        {
            return MaxLanes >= 4 ? QuantizeVector(c, l, n, dcInverse, acInverse, round) : QuantizeScalar(c, l, n, dcInverse, acInverse, round);
        }
    }

    /// <summary>
    /// How much a block's coefficients would cost, for ranking transform types: the sum of the magnitudes that survive
    /// quantization, those above <paramref name="threshold"/>, in whole units so that the order of the sum does not matter.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static long Magnitude(float[] coef, int n, float threshold)
    {
        if (coef.Length < n || (n & 3) != 0)
            throw new ArgumentException("The coefficient buffer is too small.", nameof(coef));
        long sum = 0;
        int i = 0;
        fixed (float* c = coef)
        {
            if (MaxLanes == 8 && (n & 7) == 0)
            {
                var acc = Vector256<int>.Zero;
                var t = Vector256.Create(threshold);
                for (; i < n; i += 8)
                {
                    Vector256<float> v = Vector256.Abs(Vector256.Load(c + i));
                    acc += Vector256.ConvertToInt32Native(v & Vector256.GreaterThan(v, t));
                }
                return Vector256.Sum(Vector256.WidenLower(acc) + Vector256.WidenUpper(acc));
            }
            if (MaxLanes >= 4)
            {
                var acc = Vector128<int>.Zero;
                var t = Vector128.Create(threshold);
                for (; i < n; i += 4)
                {
                    Vector128<float> v = Vector128.Abs(Vector128.Load(c + i));
                    acc += Vector128.ConvertToInt32Native(v & Vector128.GreaterThan(v, t));
                }
                return Vector128.Sum(Vector128.WidenLower(acc) + Vector128.WidenUpper(acc));
            }
            for (; i < n; i++)
            {
                float v = MathF.Abs(c[i]);
                if (v > threshold) sum += (int)v;
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool QuantizeVector(float* c, int* l, int n, float dcInverse, float acInverse, float round)
    {
        int i = 0;
        bool any = false;
        if (MaxLanes == 8 && (n & 7) == 0)
        {
            var q = Vector256.Create(acInverse).WithElement(0, dcInverse);
            var r = Vector256.Create(round);
            var seen = Vector256<int>.Zero;
            for (; i < n; i += 8)
            {
                Vector256<float> v = Vector256.Load(c + i);
                Vector256<int> m = Vector256.ConvertToInt32Native(Vector256.Abs(v) * q + r);
                Vector256<int> s = Vector256.ShiftRightArithmetic(v.AsInt32(), 31);
                ((m ^ s) - s).Store(l + i);
                seen |= m;
                q = Vector256.Create(acInverse);
            }
            return seen != Vector256<int>.Zero;
        }
        var q4 = Vector128.Create(acInverse).WithElement(0, dcInverse);
        for (; i < n; i += 4)
        {
            Vector128<float> v = Vector128.Load(c + i);
            Vector128<int> m = Vector128.ConvertToInt32Native(Vector128.Abs(v) * q4 + Vector128.Create(round));
            Vector128<int> s = Vector128.ShiftRightArithmetic(v.AsInt32(), 31);
            ((m ^ s) - s).Store(l + i);
            any |= m != Vector128<int>.Zero;
            q4 = Vector128.Create(acInverse);
        }
        return any;
    }

    private static bool QuantizeScalar(float* c, int* l, int n, float dcInverse, float acInverse, float round)
    {
        bool any = false;
        for (int i = 0; i < n; i++)
        {
            int m = (int)(MathF.Abs(c[i]) * (i == 0 ? dcInverse : acInverse) + round);
            l[i] = c[i] < 0 ? -m : m;
            any |= m != 0;
        }
        return any;
    }
}
