using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Sdcb.SimdCodecs.Avif.Av1;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>
/// Chroma upsampling for the RGB output: each luma sample takes the bilinear interpolation of the subsampled Cb / Cr
/// at its position, in integers. Along a subsampled axis a chroma sample is either centred between two luma samples
/// (chroma k at luma 2k + 0.5: luma 2k is ¼·(k − 1) + ¾·k, luma 2k + 1 is ¾·k + ¼·(k + 1)) or co-sited with the even
/// one (chroma k at luma 2k: luma 2k is k, luma 2k + 1 is ½·k + ½·(k + 1)). Every weight is a multiple of ¼, so a
/// sample is <c>(Σ wy·wx·c + 8) &gt;&gt; 4</c> with the weights in quarters, rounded once. Positions outside the
/// chroma plane take its edge sample.
/// </summary>
/// <remarks>
/// The siting comes from the AV1 sequence header's <c>chroma_sample_position</c>, which AV1 codes for 4:2:0 only:
/// 1 (vertical) co-sites horizontally, 2 (co-located) both ways, and 0 (unknown) is centred both ways, which is how
/// a 2×2 average (libavif's RGB → YUV, among others) places it. 4:2:2 is centred horizontally. (libavif's own
/// YUV → RGB ignores the field and centres every position.)
/// </remarks>
internal static class AvifChroma
{
    /// <summary>Whether chroma is co-sited with the even luma samples horizontally and vertically.</summary>
    internal readonly record struct Siting(bool CositedX, bool CositedY)
    {
        internal static Siting Of(int subX, int subY, int chromaSamplePosition) =>
            subX == 1 && subY == 1
                ? new Siting(chromaSamplePosition is 1 or 2, chromaSamplePosition == 2)
                : default;
    }

    /// <summary>
    /// The two chroma rows luma row <paramref name="y"/> interpolates and their weights in quarters (summing to 4),
    /// the rows clamped to the <paramref name="chromaHeight"/> rows of the plane.
    /// </summary>
    internal static (int RowA, int WeightA, int RowB, int WeightB) Rows(int y, int subY, bool cosited, int chromaHeight)
    {
        if (subY == 0)
            return (y, 4, y, 0);
        int k = y >> 1, last = chromaHeight - 1;
        if ((y & 1) == 0)
            return cosited ? (Math.Min(k, last), 4, Math.Min(k, last), 0) : (Math.Clamp(k - 1, 0, last), 1, Math.Min(k, last), 3);
        return cosited ? (Math.Min(k, last), 2, Math.Min(k + 1, last), 2) : (Math.Min(k, last), 3, Math.Min(k + 1, last), 1);
    }

    /// <summary>
    /// Interpolates <paramref name="dst"/>.Length chroma samples for the luma samples from an even position 2c on,
    /// horizontally subsampled: <paramref name="a"/> and <paramref name="b"/> are the two chroma rows (weights
    /// <paramref name="weightA"/> + <paramref name="weightB"/> = 4) from chroma column c − 1 on, each holding at least
    /// <c>dst.Length / 2 + 2</c> samples (the caller replicates the plane's edge into them).
    /// </summary>
    internal static void UpsampleRow<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, int weightA, int weightB, bool cositedX, Span<T> dst)
        where T : unmanaged
    {
        int need = (dst.Length >> 1) + 2;
        if (a.Length < need || b.Length < need)
            throw new ArgumentException("The chroma rows are too short for the luma row.");
        int done = Vector128.IsHardwareAccelerated ? UpsampleRowVector(a, b, weightA, weightB, cositedX, dst) : 0;
        UpsampleRowScalar(a, b, weightA, weightB, cositedX, dst, done);
    }

    /// <summary>The scalar twin of <see cref="UpsampleRowVector"/>, from output sample <paramref name="start"/> (even).</summary>
    internal static void UpsampleRowScalar<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, int weightA, int weightB, bool cositedX,
        Span<T> dst, int start) where T : unmanaged
    {
        // Even outputs: e0·V[k] + e1·V[k + 1]; odd outputs: o1·V[k + 1] + o2·V[k + 2], with V = wa·a + wb·b.
        int e0 = cositedX ? 0 : 1, e1 = cositedX ? 4 : 3, o1 = cositedX ? 2 : 3, o2 = cositedX ? 2 : 1;
        for (int x = start; x < dst.Length; x++)
        {
            int k = x >> 1;
            int v1 = weightA * Px.Get(a[k + 1]) + weightB * Px.Get(b[k + 1]);
            int sum = (x & 1) == 0
                ? e0 * (weightA * Px.Get(a[k]) + weightB * Px.Get(b[k])) + e1 * v1
                : o1 * v1 + o2 * (weightA * Px.Get(a[k + 2]) + weightB * Px.Get(b[k + 2]));
            dst[x] = Px.Make<T>((sum + 8) >> 4);
        }
    }

    /// <summary>
    /// <see cref="UpsampleRow{T}"/> eight outputs at a time in 16-bit lanes; returns how many it wrote (a multiple of
    /// 8). No lane overflows: a sample has at most 12 bits, V = wa·a + wb·b is at most 4 · 4095, and an output sum
    /// at most 16 · 4095 + 8 = 65528. Output lane l reads V[k + l/2] and V[k + l/2 + 1] (even l) or V[k + l/2 + 1]
    /// and V[k + l/2 + 2] (odd l), which two shuffles of V[k .. k + 8) line up with per-lane weights.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int UpsampleRowVector<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, int weightA, int weightB, bool cositedX,
        Span<T> dst) where T : unmanaged
    {
        int n = dst.Length;
        // Every load below reads a[k .. k + 8) and b[k .. k + 8) with k = x / 2: inside both while k + 8 <= length.
        int len = Math.Min(a.Length, b.Length);
        ref T aRef = ref MemoryMarshal.GetReference(a);
        ref T bRef = ref MemoryMarshal.GetReference(b);
        ref T dRef = ref MemoryMarshal.GetReference(dst);
        var wa = Vector128.Create((ushort)weightA);
        var wb = Vector128.Create((ushort)weightB);
        Vector128<ushort> w0 = cositedX ? Vector128.Create((ushort)0, 2, 0, 2, 0, 2, 0, 2) : Vector128.Create((ushort)1, 3, 1, 3, 1, 3, 1, 3);
        Vector128<ushort> w1 = cositedX ? Vector128.Create((ushort)4, 2, 4, 2, 4, 2, 4, 2) : Vector128.Create((ushort)3, 1, 3, 1, 3, 1, 3, 1);
        var round = Vector128.Create((ushort)8);
        int x = 0;
        for (; x + 8 <= n && (x >> 1) + 8 <= len; x += 8)
        {
            nint k = x >> 1;
            var v = wa * Px.Load8U16(ref Unsafe.Add(ref aRef, k)) + wb * Px.Load8U16(ref Unsafe.Add(ref bRef, k));
            var s0 = Vector128.Shuffle(v, Vector128.Create((ushort)0, 1, 1, 2, 2, 3, 3, 4));
            var s1 = Vector128.Shuffle(v, Vector128.Create((ushort)1, 2, 2, 3, 3, 4, 4, 5));
            var o = Vector128.ShiftRightLogical(w0 * s0 + w1 * s1 + round, 4);
            Px.Store8U16(ref Unsafe.Add(ref dRef, (nint)x), o);
        }
        return x;
    }
}
