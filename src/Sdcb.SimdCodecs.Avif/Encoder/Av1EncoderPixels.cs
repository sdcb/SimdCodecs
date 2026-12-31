using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// The encoder's work on the source and reconstructed planes, behind one virtual call per block so that the search stays
/// free of the sample type (as <see cref="Av1PixelOps"/> does for the decoder). Both pictures have the same layout, so
/// one offset addresses a sample in either.
/// </summary>
internal abstract class Av1EncoderPixels
{
    internal static Av1EncoderPixels Create(Av1Picture source, Av1Picture recon) =>
        source.BytePlanes ? new Av1EncoderPixels<byte>(source, recon) : new Av1EncoderPixels<ushort>(source, recon);

    /// <summary>source - reconstruction of a w x h block, rows packed.</summary>
    internal abstract void Residual(int plane, int x, int y, int w, int h, float[] dst);
    internal abstract void Residual(int plane, int x, int y, int w, int h, Span<int> dst);

    /// <summary>The squared error of the reconstruction.</summary>
    internal abstract long Sse(int plane, int x, int y, int w, int h);

    /// <summary>Copies a block of the reconstruction out to, or back from, a packed buffer of samples.</summary>
    internal abstract void Save(int plane, int x, int y, int w, int h, ushort[] dst, int offset);
    internal abstract void Restore(int plane, int x, int y, int w, int h, ushort[] src, int offset);

    internal abstract int Source(int plane, int x, int y);

    /// <summary>The sum and the sum of squares of an 8x8 block of the source's luma.</summary>
    internal abstract (int Sum, long Squares) SourceMoments(int x, int y);
    internal abstract int Recon(int plane, int x, int y);

    /// <summary>
    /// The sum of absolute luma differences between a source block and the block of <paramref name="reference"/> displaced by
    /// (my, mx) whole samples; <see cref="long.MaxValue"/> when that leaves the reference's planes.
    /// </summary>
    internal abstract long Sad(Av1Picture reference, int x, int y, int w, int h, int my, int mx);

    /// <summary>
    /// The sum of absolute Hadamard coefficients of a packed residual, scaled to an orthonormal transform: 8x8 blocks, or
    /// 4x4 when a side is 4.
    /// </summary>
    internal static unsafe float Satd(float[] residual, int w, int h)
    {
        if (residual.Length < w * h)
            throw new ArgumentException("The residual is too small.", nameof(residual));
        int n = Math.Min(w, h) >= 8 ? 8 : 4;
        double sum = 0;
        fixed (float* r = residual)
        {
            for (int y = 0; y < h; y += n)
            {
                for (int x = 0; x < w; x += n)
                {
                    float* p = r + y * w + x;
                    if (n == 8)
                    {
                        sum += Av1ForwardTransform.MaxLanes switch
                        {
                            8 => Hadamard8<Lanes8, Vector256<float>>(p, w),
                            4 => Hadamard8<Lanes4, Vector128<float>>(p, w),
                            _ => Hadamard8<Lanes1, float>(p, w),
                        };
                    }
                    else
                    {
                        sum += 2 * Hadamard4(p, w);
                    }
                }
            }
        }
        return (float)(sum / 8);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private static unsafe double Hadamard8<L, V>(float* p, int stride) where L : struct, IFloatLanes<V> where V : unmanaged
    {
        float* t = stackalloc float[64];
        float* u = stackalloc float[64];
        for (int c = 0; c < 8; c += L.Count)
            Butterfly8<L, V>(p + c, stride, t + c);
        Av1ForwardTransform.Transpose(t, u, 8, 8);
        double sum = 0;
        for (int c = 0; c < 8; c += L.Count)
        {
            Butterfly8<L, V>(u + c, 8, t + c);
            V s = L.Abs(L.Load(t + c));
            for (int i = 1; i < 8; i++)
                s = L.Add(s, L.Abs(L.Load(t + i * 8 + c)));
            sum += L.Sum(s);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Butterfly8<L, V>(float* p, int stride, float* d) where L : struct, IFloatLanes<V> where V : unmanaged
    {
        V a0 = L.Load(p), a1 = L.Load(p + stride), a2 = L.Load(p + 2 * stride), a3 = L.Load(p + 3 * stride);
        V a4 = L.Load(p + 4 * stride), a5 = L.Load(p + 5 * stride), a6 = L.Load(p + 6 * stride), a7 = L.Load(p + 7 * stride);
        V b0 = L.Add(a0, a4), b1 = L.Add(a1, a5), b2 = L.Add(a2, a6), b3 = L.Add(a3, a7);
        V b4 = L.Sub(a0, a4), b5 = L.Sub(a1, a5), b6 = L.Sub(a2, a6), b7 = L.Sub(a3, a7);
        V c0 = L.Add(b0, b2), c1 = L.Add(b1, b3), c2 = L.Sub(b0, b2), c3 = L.Sub(b1, b3);
        V c4 = L.Add(b4, b6), c5 = L.Add(b5, b7), c6 = L.Sub(b4, b6), c7 = L.Sub(b5, b7);
        L.Store(d, L.Add(c0, c1)); L.Store(d + 8, L.Sub(c0, c1));
        L.Store(d + 16, L.Add(c2, c3)); L.Store(d + 24, L.Sub(c2, c3));
        L.Store(d + 32, L.Add(c4, c5)); L.Store(d + 40, L.Sub(c4, c5));
        L.Store(d + 48, L.Add(c6, c7)); L.Store(d + 56, L.Sub(c6, c7));
    }

    private static unsafe double Hadamard4(float* p, int stride)
    {
        float* t = stackalloc float[16];
        for (int x = 0; x < 4; x++)
        {
            float a = p[x] + p[2 * stride + x], b = p[stride + x] + p[3 * stride + x];
            float c = p[x] - p[2 * stride + x], d = p[stride + x] - p[3 * stride + x];
            t[x] = a + b; t[4 + x] = a - b; t[8 + x] = c + d; t[12 + x] = c - d;
        }
        double sum = 0;
        for (int y = 0; y < 16; y += 4)
        {
            float a = t[y] + t[y + 2], b = t[y + 1] + t[y + 3], c = t[y] - t[y + 2], d = t[y + 1] - t[y + 3];
            sum += MathF.Abs(a + b) + MathF.Abs(a - b) + MathF.Abs(c + d) + MathF.Abs(c - d);
        }
        return sum;
    }
}

internal sealed class Av1EncoderPixels<T>(Av1Picture source, Av1Picture recon) : Av1EncoderPixels where T : unmanaged
{
    private readonly T[][] _src = source.PlanesOf<T>();
    private readonly T[][] _rec = recon.PlanesOf<T>();
    private readonly int[] _stride = recon.PlaneStrides;

    /// <summary>Checks that a block lies in both planes, which proves every access of the unchecked loops below.</summary>
    private int Offset(int plane, int x, int y, int w, int h)
    {
        int stride = _stride[plane];
        int last = (y + h - 1) * stride + x + w - 1;
        if (x < 0 || y < 0 || x + w > stride || last >= _src[plane].Length || last >= _rec[plane].Length)
            throw new ArgumentOutOfRangeException(nameof(x), "The block lies outside the picture.");
        return y * stride + x;
    }

    internal override int Source(int plane, int x, int y) => Px.Get(_src[plane][y * _stride[plane] + x]);

    internal override (int Sum, long Squares) SourceMoments(int x, int y)
    {
        int at = Offset(0, x, y, 8, 8), stride = _stride[0];
        T[] s = _src[0];
        int sum = 0;
        long squares = 0;
        for (int i = 0; i < 8; i++, at += stride)
        {
            if (Av1ForwardTransform.MaxLanes >= 4)
            {
                // In range: Offset checked the block.
                Vector128<short> v = Px.Load8U16(ref s[at]).AsInt16();
                var (lo, hi) = Vector128.Widen(v);
                sum += Vector128.Sum(lo + hi);
                squares += Vector128.Sum(lo * lo + hi * hi);
            }
            else
            {
                for (int j = 0; j < 8; j++)
                {
                    int v = Px.Get(s[at + j]);
                    sum += v;
                    squares += v * v;
                }
            }
        }
        return (sum, squares);
    }

    internal override int Recon(int plane, int x, int y) => Px.Get(_rec[plane][y * _stride[plane] + x]);

    internal override long Sad(Av1Picture reference, int x, int y, int w, int h, int my, int mx)
    {
        int stride = _stride[0], rx = x + mx, ry = y + my;
        int at = Offset(0, x, y, w, h);
        if (rx < 0 || ry < 0 || rx + w > stride || ry + h > reference.PlaneHeights[0] || reference.PlaneStrides[0] != stride)
            return long.MaxValue;
        return SadCore(ref _src[0][at], ref reference.PlanesOf<T>()[0][ry * stride + rx], stride, w, h);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long SadCore(ref T s, ref T r, int stride, int w, int h)
    {
        // Range: the caller checked both w x h blocks against their planes.
        long sum = 0;
        for (int i = 0; i < h; i++)
        {
            nint j = 0;
            int row = 0;
            if (Av1ForwardTransform.MaxLanes >= 4)
            {
                var acc = Vector128<int>.Zero;
                for (; j <= w - 8; j += 8)
                {
                    Vector128<short> d = Vector128.Abs((Px.Load8U16(ref Unsafe.Add(ref s, j)) - Px.Load8U16(ref Unsafe.Add(ref r, j))).AsInt16());
                    acc += Vector128.WidenLower(d) + Vector128.WidenUpper(d);
                }
                row = Vector128.Sum(acc);
            }
            for (; j < w; j++)
                row += Math.Abs(Px.Get(Unsafe.Add(ref s, j)) - Px.Get(Unsafe.Add(ref r, j)));
            sum += row;
            s = ref Unsafe.Add(ref s, (nint)stride);
            r = ref Unsafe.Add(ref r, (nint)stride);
        }
        return sum;
    }

    internal override void Residual(int plane, int x, int y, int w, int h, float[] dst)
    {
        int at = Offset(plane, x, y, w, h);
        if (dst.Length < w * h)
            throw new ArgumentException("The residual buffer is too small.", nameof(dst));
        ResidualCore(ref _src[plane][at], ref _rec[plane][at], _stride[plane], w, h, ref MemoryMarshal.GetArrayDataReference(dst));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ResidualCore(ref T s, ref T r, int stride, int w, int h, ref float d)
    {
        // Range: the caller checked the w x h block in both planes and w * h floats in dst; w is a multiple of the step.
        for (int i = 0; i < h; i++)
        {
            nint j = 0;
            if (Av1ForwardTransform.MaxLanes == 8 && w >= 8)
            {
                for (; j < w; j += 8)
                    Vector256.ConvertToSingle(Px.Load8V256(ref Unsafe.Add(ref s, j)) - Px.Load8V256(ref Unsafe.Add(ref r, j))).StoreUnsafe(ref Unsafe.Add(ref d, j));
            }
            else if (Av1ForwardTransform.MaxLanes >= 4)
            {
                for (; j < w; j += 4)
                    Vector128.ConvertToSingle(Px.Load4(ref Unsafe.Add(ref s, j)) - Px.Load4(ref Unsafe.Add(ref r, j))).StoreUnsafe(ref Unsafe.Add(ref d, j));
            }
            for (; j < w; j++)
                Unsafe.Add(ref d, j) = Px.Get(Unsafe.Add(ref s, j)) - Px.Get(Unsafe.Add(ref r, j));
            s = ref Unsafe.Add(ref s, (nint)stride);
            r = ref Unsafe.Add(ref r, (nint)stride);
            d = ref Unsafe.Add(ref d, (nint)w);
        }
    }

    internal override void Residual(int plane, int x, int y, int w, int h, Span<int> dst)
    {
        int at = Offset(plane, x, y, w, h);
        T[] s = _src[plane], r = _rec[plane];
        for (int i = 0; i < h; i++, at += _stride[plane])
        {
            for (int j = 0; j < w; j++)
                dst[i * w + j] = Px.Get(s[at + j]) - Px.Get(r[at + j]);
        }
    }

    internal override long Sse(int plane, int x, int y, int w, int h)
    {
        int at = Offset(plane, x, y, w, h);
        return SseCore(ref _src[plane][at], ref _rec[plane][at], _stride[plane], w, h);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long SseCore(ref T s, ref T r, int stride, int w, int h)
    {
        // Range: the caller checked the block in both planes. A row's sum fits 32 bits: 128 squares of 12-bit differences.
        long sum = 0;
        for (int i = 0; i < h; i++)
        {
            nint j = 0;
            int row = 0;
            if (Av1ForwardTransform.MaxLanes == 8 && w >= 16)
            {
                var acc = Vector256<int>.Zero;
                for (; j <= w - 16; j += 16)
                {
                    Vector256<short> d = (Px.Load16U16V256(ref Unsafe.Add(ref s, j)) - Px.Load16U16V256(ref Unsafe.Add(ref r, j))).AsInt16();
                    acc += System.Runtime.Intrinsics.X86.Avx2.MultiplyAddAdjacent(d, d);
                }
                row = Vector256.Sum(acc);
            }
            if (Av1ForwardTransform.MaxLanes >= 4)
            {
                var acc = Vector128<int>.Zero;
                for (; j <= w - 4; j += 4)
                {
                    Vector128<int> d = Px.Load4(ref Unsafe.Add(ref s, j)) - Px.Load4(ref Unsafe.Add(ref r, j));
                    acc += d * d;
                }
                row += Vector128.Sum(acc);
            }
            for (; j < w; j++)
            {
                int d = Px.Get(Unsafe.Add(ref s, j)) - Px.Get(Unsafe.Add(ref r, j));
                row += d * d;
            }
            sum += (uint)row;
            s = ref Unsafe.Add(ref s, (nint)stride);
            r = ref Unsafe.Add(ref r, (nint)stride);
        }
        return sum;
    }

    internal override void Save(int plane, int x, int y, int w, int h, ushort[] dst, int offset)
    {
        int at = Offset(plane, x, y, w, h);
        for (int i = 0; i < h; i++, at += _stride[plane], offset += w)
        {
            // A byte row is stored as bytes in the first half of its ushorts.
            MemoryMarshal.AsBytes(_rec[plane].AsSpan(at, w)).CopyTo(MemoryMarshal.AsBytes(dst.AsSpan(offset, w)));
        }
    }

    internal override void Restore(int plane, int x, int y, int w, int h, ushort[] src, int offset)
    {
        int at = Offset(plane, x, y, w, h);
        for (int i = 0; i < h; i++, at += _stride[plane], offset += w)
            MemoryMarshal.Cast<ushort, T>(src.AsSpan(offset, w))[..w].CopyTo(_rec[plane].AsSpan(at, w));
    }
}
