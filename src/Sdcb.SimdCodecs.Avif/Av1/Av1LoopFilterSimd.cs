using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// Vector128 twin of <see cref="Av1LoopFilter.FilterEdgeScalar"/>: the four samples of an edge segment are the four
/// int32 lanes. Every decision of §7.14.6 (filter mask, hev, flat, flat2) becomes a lane mask, each candidate filter
/// is computed for all lanes with the scalar code's integer operations, and the masks pick per lane what the scalar
/// code would have written. Lanes the mask rejects keep their samples.
/// </summary>
internal static partial class Av1LoopFilter
{
    /// <summary>Tap k (p0 is k = -1, q0 is k = 0) of the four lanes at index k + 8.</summary>
    [InlineArray(16)]
    private struct Taps
    {
        private Vector128<int> _e0;
    }

    /// <summary>Whether a vertical edge's four rows can be loaded as rows and transposed (else gathered per sample).</summary>
    private static bool CanTranspose => Sse2.IsSupported || AdvSimd.Arm64.IsSupported;

    [SkipLocalsInit] // every tap read is loaded first: the decisions and filters read only taps inside the reach
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void FilterEdgeVector<T>(
        T[] buf, int stride, int bitDepth, int plane,
        int x, int y, int limit, int blimit, int thresh, int dx, int dy, int filterSize)
        where T : unmanaged
    {
        int filterLen = filterSize == 4 ? 4 : plane != 0 ? 6 : filterSize == 8 ? 8 : 16;
        // Taps k in [-reach, reach) across the edge, as many as the scalar code may read.
        int reach = filterLen == 4 ? 2 : filterLen == 6 ? 3 : filterLen == 8 ? 4 : 7;
        int pos = y * stride + x;
        bool vertical = dx != 0;
        bool transpose = vertical && CanTranspose;
        // A vertical edge on the transpose path reads and writes whole rows [x - w, x + w) of rows y .. y + 3; otherwise
        // the extremes are the first lane's tap -reach and the last lane's tap reach - 1. One check covers every index
        // below; out of range only for malformed geometry, which takes the bounds-checked scalar path.
        int w = filterLen == 16 ? 8 : 4;
        int across = vertical ? 1 : stride;
        int along = vertical ? stride : 1;
        long lo = transpose ? pos - w : pos - (long)reach * across;
        long hi = transpose ? pos + 3L * stride + w - 1 : pos + 3L * along + (long)(reach - 1) * across;
        if (lo < 0 || hi >= buf.Length)
        {
            FilterEdgeScalar(buf, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);
            return;
        }

        ref T b = ref MemoryMarshal.GetArrayDataReference(buf);
        Unsafe.SkipInit(out Taps t);
        if (transpose)
        {
            if (w == 8)
            {
                LoadTransposed(ref b, pos - 8, stride, ref t[0]);
                LoadTransposed(ref b, pos, stride, ref t[8]);
            }
            else
            {
                LoadTransposed(ref b, pos - 4, stride, ref t[4]);
            }
        }
        else
        {
            for (int k = -reach; k < reach; k++)
                t[k + 8] = vertical ? Gather(ref b, pos + k, stride) : Load4(ref b, pos + k * stride);
        }

        int bdShift = bitDepth - 8;
        var limitBd = Vector128.Create(limit << bdShift);
        var flatThresh = Vector128.Create(1 << bdShift);

        Vector128<int> p1 = t[6], p0 = t[7], q0 = t[8], q1 = t[9];
        var ap1p0 = Vector128.Abs(p1 - p0);
        var aq1q0 = Vector128.Abs(q1 - q0);
        var mask = Vector128.LessThanOrEqual(Vector128.Max(ap1p0, aq1q0), limitBd)
                 & Vector128.LessThanOrEqual(Vector128.Abs(p0 - q0) * 2 + Vector128.ShiftRightArithmetic(Vector128.Abs(p1 - q1), 1), Vector128.Create(blimit << bdShift));

        Vector128<int> p2 = default, q2 = default, p3 = default, q3 = default;
        if (filterLen >= 6)
        {
            p2 = t[5];
            q2 = t[10];
            mask &= Vector128.LessThanOrEqual(Vector128.Max(Vector128.Abs(p2 - p1), Vector128.Abs(q2 - q1)), limitBd);
        }
        if (filterLen >= 8)
        {
            p3 = t[4];
            q3 = t[11];
            mask &= Vector128.LessThanOrEqual(Vector128.Max(Vector128.Abs(p3 - p2), Vector128.Abs(q3 - q2)), limitBd);
        }
        if (mask == Vector128<int>.Zero)
            return;

        var threshBd = Vector128.Create(thresh << bdShift);
        var hev = Vector128.GreaterThan(Vector128.Max(ap1p0, aq1q0), threshBd);

        Vector128<int> flat = Vector128<int>.Zero;
        if (filterSize >= 8)
        {
            var d = Vector128.Max(Vector128.Max(ap1p0, aq1q0), Vector128.Max(Vector128.Abs(p2 - p0), Vector128.Abs(q2 - q0)));
            if (filterLen >= 8)
                d = Vector128.Max(d, Vector128.Max(Vector128.Abs(p3 - p0), Vector128.Abs(q3 - q0)));
            flat = Vector128.LessThanOrEqual(d, flatThresh) & mask;
        }
        var narrowMask = mask & ~flat;

        // Each filter writes its outputs in its own lanes only; the lane sets are disjoint, so a later filter reads
        // the original taps in every lane it keeps.
        if (narrowMask != Vector128<int>.Zero)
            Narrow(ref t, narrowMask, hev, bitDepth, p1, p0, q0, q1);

        if (flat != Vector128<int>.Zero)
        {
            if (filterLen == 6)
            {
                Wide6(ref t, flat);
            }
            else
            {
                Vector128<int> flat2 = Vector128<int>.Zero;
                if (filterSize >= 16)
                {
                    var d2 = Vector128.Max(
                        Vector128.Max(Vector128.Abs(t[3] - p0), Vector128.Abs(t[12] - q0)),
                        Vector128.Max(Vector128.Max(Vector128.Abs(t[2] - p0), Vector128.Abs(t[13] - q0)),
                                      Vector128.Max(Vector128.Abs(t[1] - p0), Vector128.Abs(t[14] - q0))));
                    flat2 = Vector128.LessThanOrEqual(d2, flatThresh) & flat;
                }
                var wide8 = flat & ~flat2;
                if (wide8 != Vector128<int>.Zero)
                    Wide8(ref t, wide8);
                if (flat2 != Vector128<int>.Zero)
                    Wide16(ref t, flat2);
            }
        }

        if (transpose)
        {
            if (w == 8)
            {
                StoreTransposed(ref b, pos - 8, stride, ref t[0]);
                StoreTransposed(ref b, pos, stride, ref t[8]);
            }
            else
            {
                StoreTransposed(ref b, pos - 4, stride, ref t[4]);
            }
            return;
        }

        // Narrow changes p1..q1, the wide filters at most p5..q5 (taps -6 .. 5).
        int written = filterSize >= 16 ? 6 : filterLen == 8 ? 3 : 2;
        for (int k = -written; k < written; k++)
        {
            if (vertical)
                Scatter(ref b, pos + k, stride, t[k + 8]);
            else
                Store4(ref b, pos + k * stride, t[k + 8]);
        }
    }

    private static void Narrow(ref Taps t, Vector128<int> m, Vector128<int> hev, int bitDepth,
        Vector128<int> p1, Vector128<int> p0, Vector128<int> q0, Vector128<int> q1)
    {
        int halfS = 1 << (bitDepth - 1);
        var half = Vector128.Create(halfS);
        var min = Vector128.Create(-halfS);
        var max = Vector128.Create(halfS - 1);

        var ps1 = p1 - half;
        var ps0 = p0 - half;
        var qs0 = q0 - half;
        var qs1 = q1 - half;

        var filter = hev & Vector128.Clamp(ps1 - qs1, min, max);
        filter = Vector128.Clamp(filter + (qs0 - ps0) * 3, min, max);
        var filter1 = Vector128.ShiftRightArithmetic(Vector128.Clamp(filter + Vector128.Create(4), min, max), 3);
        var filter2 = Vector128.ShiftRightArithmetic(Vector128.Clamp(filter + Vector128.Create(3), min, max), 3);

        t[8] = Vector128.ConditionalSelect(m, Vector128.Clamp(qs0 - filter1, min, max) + half, t[8]);
        t[7] = Vector128.ConditionalSelect(m, Vector128.Clamp(ps0 + filter2, min, max) + half, t[7]);

        var m2 = m & ~hev;
        var f = Vector128.ShiftRightArithmetic(filter1 + Vector128<int>.One, 1);
        t[9] = Vector128.ConditionalSelect(m2, Vector128.Clamp(qs1 - f, min, max) + half, t[9]);
        t[6] = Vector128.ConditionalSelect(m2, Vector128.Clamp(ps1 + f, min, max) + half, t[6]);
    }

    // The wide filters of §7.14.6.4 written out: output i is Round2 of the taps s[Clip3(-(n + 1), n, i + j)] over
    // j in [-n, n], weight 2 for |j| <= n2 and 1 otherwise. The sums below are those weights collected per tap (the
    // same integers added), so they equal the scalar sliding window exactly.

    /// <summary>Chroma 6-tap (n = 2, n2 = 1, log2 3): p1..q1.</summary>
    private static void Wide6(ref Taps t, Vector128<int> m)
    {
        Vector128<int> p2 = t[5], p1 = t[6], p0 = t[7], q0 = t[8], q1 = t[9], q2 = t[10];
        var r = Vector128.Create(4);
        var op1 = Vector128.ShiftRightArithmetic(p2 * 3 + ((p1 + p0) << 1) + q0 + r, 3);
        var op0 = Vector128.ShiftRightArithmetic(p2 + ((p1 + p0 + q0) << 1) + q1 + r, 3);
        var oq0 = Vector128.ShiftRightArithmetic(p1 + ((p0 + q0 + q1) << 1) + q2 + r, 3);
        var oq1 = Vector128.ShiftRightArithmetic(p0 + ((q0 + q1) << 1) + q2 * 3 + r, 3);
        t[6] = Vector128.ConditionalSelect(m, op1, p1);
        t[7] = Vector128.ConditionalSelect(m, op0, p0);
        t[8] = Vector128.ConditionalSelect(m, oq0, q0);
        t[9] = Vector128.ConditionalSelect(m, oq1, q1);
    }

    /// <summary>Luma 8-tap (n = 3, n2 = 0, log2 3): p2..q2.</summary>
    private static void Wide8(ref Taps t, Vector128<int> m)
    {
        Vector128<int> p3 = t[4], p2 = t[5], p1 = t[6], p0 = t[7], q0 = t[8], q1 = t[9], q2 = t[10], q3 = t[11];
        var r = Vector128.Create(4);
        var op2 = Vector128.ShiftRightArithmetic(p3 * 3 + (p2 << 1) + p1 + p0 + q0 + r, 3);
        var op1 = Vector128.ShiftRightArithmetic(((p3 + p1) << 1) + p2 + p0 + q0 + q1 + r, 3);
        var op0 = Vector128.ShiftRightArithmetic(p3 + p2 + p1 + (p0 << 1) + q0 + q1 + q2 + r, 3);
        var oq0 = Vector128.ShiftRightArithmetic(p2 + p1 + p0 + (q0 << 1) + q1 + q2 + q3 + r, 3);
        var oq1 = Vector128.ShiftRightArithmetic(p1 + p0 + q0 + ((q1 + q3) << 1) + q2 + r, 3);
        var oq2 = Vector128.ShiftRightArithmetic(p0 + q0 + q1 + (q2 << 1) + q3 * 3 + r, 3);
        t[5] = Vector128.ConditionalSelect(m, op2, p2);
        t[6] = Vector128.ConditionalSelect(m, op1, p1);
        t[7] = Vector128.ConditionalSelect(m, op0, p0);
        t[8] = Vector128.ConditionalSelect(m, oq0, q0);
        t[9] = Vector128.ConditionalSelect(m, oq1, q1);
        t[10] = Vector128.ConditionalSelect(m, oq2, q2);
    }

    /// <summary>
    /// Luma 16-tap (n = 6, n2 = 1, log2 4): p5..q5. sum is the weight-1 window over s[Clip3(-7, 6, i + j)], j in
    /// [-6, 6], sliding one tap per output; the weight-2 taps add s[i - 1] + s[i] + s[i + 1] once more.
    /// </summary>
    private static void Wide16(ref Taps t, Vector128<int> m)
    {
        Vector128<int> p6 = t[1], p5 = t[2], p4 = t[3], p3 = t[4], p2 = t[5], p1 = t[6], p0 = t[7];
        Vector128<int> q0 = t[8], q1 = t[9], q2 = t[10], q3 = t[11], q4 = t[12], q5 = t[13], q6 = t[14];
        var r = Vector128.Create(8);
        var sum = p6 * 6 + p5 + p4 + p3 + p2 + p1 + p0 + q0 + r; // i = -6: taps -12 .. 0
        var op5 = Vector128.ShiftRightArithmetic(sum + p6 + p5 + p4, 4);
        sum += q1 - p6;                                            // i = -5: drops tap -12 (p6), adds 1
        var op4 = Vector128.ShiftRightArithmetic(sum + p5 + p4 + p3, 4);
        sum += q2 - p6;
        var op3 = Vector128.ShiftRightArithmetic(sum + p4 + p3 + p2, 4);
        sum += q3 - p6;
        var op2 = Vector128.ShiftRightArithmetic(sum + p3 + p2 + p1, 4);
        sum += q4 - p6;
        var op1 = Vector128.ShiftRightArithmetic(sum + p2 + p1 + p0, 4);
        sum += q5 - p6;
        var op0 = Vector128.ShiftRightArithmetic(sum + p1 + p0 + q0, 4);
        sum += q6 - p6;                                            // i = 0: drops tap -7 (p6), adds 6
        var oq0 = Vector128.ShiftRightArithmetic(sum + p0 + q0 + q1, 4);
        sum += q6 - p5;                                            // i = 1: drops -6, adds 7 -> 6
        var oq1 = Vector128.ShiftRightArithmetic(sum + q0 + q1 + q2, 4);
        sum += q6 - p4;
        var oq2 = Vector128.ShiftRightArithmetic(sum + q1 + q2 + q3, 4);
        sum += q6 - p3;
        var oq3 = Vector128.ShiftRightArithmetic(sum + q2 + q3 + q4, 4);
        sum += q6 - p2;
        var oq4 = Vector128.ShiftRightArithmetic(sum + q3 + q4 + q5, 4);
        sum += q6 - p1;
        var oq5 = Vector128.ShiftRightArithmetic(sum + q4 + q5 + q6, 4);
        t[2] = Vector128.ConditionalSelect(m, op5, p5);
        t[3] = Vector128.ConditionalSelect(m, op4, p4);
        t[4] = Vector128.ConditionalSelect(m, op3, p3);
        t[5] = Vector128.ConditionalSelect(m, op2, p2);
        t[6] = Vector128.ConditionalSelect(m, op1, p1);
        t[7] = Vector128.ConditionalSelect(m, op0, p0);
        t[8] = Vector128.ConditionalSelect(m, oq0, q0);
        t[9] = Vector128.ConditionalSelect(m, oq1, q1);
        t[10] = Vector128.ConditionalSelect(m, oq2, q2);
        t[11] = Vector128.ConditionalSelect(m, oq3, q3);
        t[12] = Vector128.ConditionalSelect(m, oq4, q4);
        t[13] = Vector128.ConditionalSelect(m, oq5, q5);
    }

    /// <summary>
    /// Eight columns of four rows starting at <paramref name="index"/>: column c becomes tap vector dst[c] (rows as
    /// lanes), by the usual 16-bit, 32-bit interleave transpose.
    /// Byte samples widen to 16-bit lanes as the rows load; <see cref="StoreTransposed"/> narrows them back.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTransposed<T>(ref T b, int index, int stride, ref Vector128<int> dst)
        where T : unmanaged
    {
        var r0 = Px.Load8U16(ref Unsafe.Add(ref b, (nint)index));
        var r1 = Px.Load8U16(ref Unsafe.Add(ref b, (nint)(index + stride)));
        var r2 = Px.Load8U16(ref Unsafe.Add(ref b, (nint)(index + 2 * stride)));
        var r3 = Px.Load8U16(ref Unsafe.Add(ref b, (nint)(index + 3 * stride)));
        var a0 = Zip1(r0, r1).AsUInt32(); // r0c0 r1c0 r0c1 r1c1 r0c2 r1c2 r0c3 r1c3
        var a1 = Zip1(r2, r3).AsUInt32();
        var a2 = Zip2(r0, r1).AsUInt32(); // columns 4..7
        var a3 = Zip2(r2, r3).AsUInt32();
        var c01 = Zip1(a0, a1).AsUInt16(); // column 0 rows 0..3, column 1 rows 0..3
        var c23 = Zip2(a0, a1).AsUInt16();
        var c45 = Zip1(a2, a3).AsUInt16();
        var c67 = Zip2(a2, a3).AsUInt16();
        Unsafe.Add(ref dst, 0) = Vector128.WidenLower(c01).AsInt32();
        Unsafe.Add(ref dst, 1) = Vector128.WidenUpper(c01).AsInt32();
        Unsafe.Add(ref dst, 2) = Vector128.WidenLower(c23).AsInt32();
        Unsafe.Add(ref dst, 3) = Vector128.WidenUpper(c23).AsInt32();
        Unsafe.Add(ref dst, 4) = Vector128.WidenLower(c45).AsInt32();
        Unsafe.Add(ref dst, 5) = Vector128.WidenUpper(c45).AsInt32();
        Unsafe.Add(ref dst, 6) = Vector128.WidenLower(c67).AsInt32();
        Unsafe.Add(ref dst, 7) = Vector128.WidenUpper(c67).AsInt32();
    }

    /// <summary>The inverse of <see cref="LoadTransposed"/>: tap vectors src[0..7] back to four rows of eight samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTransposed<T>(ref T b, int index, int stride, ref Vector128<int> src)
        where T : unmanaged
    {
        // Samples are in [0, 2^bitDepth), so the unsigned narrowing is exact.
        var c01 = Vector128.Narrow(Unsafe.Add(ref src, 0).AsUInt32(), Unsafe.Add(ref src, 1).AsUInt32());
        var c23 = Vector128.Narrow(Unsafe.Add(ref src, 2).AsUInt32(), Unsafe.Add(ref src, 3).AsUInt32());
        var c45 = Vector128.Narrow(Unsafe.Add(ref src, 4).AsUInt32(), Unsafe.Add(ref src, 5).AsUInt32());
        var c67 = Vector128.Narrow(Unsafe.Add(ref src, 6).AsUInt32(), Unsafe.Add(ref src, 7).AsUInt32());
        var v0 = Zip1(c01, c23); // c0r0 c2r0 c0r1 c2r1 c0r2 c2r2 c0r3 c2r3
        var v1 = Zip2(c01, c23); // c1r0 c3r0 ...
        var v2 = Zip1(c45, c67);
        var v3 = Zip2(c45, c67);
        var w0 = Zip1(v0, v1).AsUInt64(); // row 0 c0..c3 | row 1 c0..c3
        var w1 = Zip2(v0, v1).AsUInt64(); // row 2 | row 3
        var w2 = Zip1(v2, v3).AsUInt64(); // row 0 c4..c7 | row 1 c4..c7
        var w3 = Zip2(v2, v3).AsUInt64();
        Px.Store8U16(ref Unsafe.Add(ref b, (nint)index), Zip1(w0, w2).AsUInt16());
        Px.Store8U16(ref Unsafe.Add(ref b, (nint)(index + stride)), Zip2(w0, w2).AsUInt16());
        Px.Store8U16(ref Unsafe.Add(ref b, (nint)(index + 2 * stride)), Zip1(w1, w3).AsUInt16());
        Px.Store8U16(ref Unsafe.Add(ref b, (nint)(index + 3 * stride)), Zip2(w1, w3).AsUInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Zip1(Vector128<ushort> a, Vector128<ushort> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.ZipLow(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Zip2(Vector128<ushort> a, Vector128<ushort> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.ZipHigh(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Zip1(Vector128<uint> a, Vector128<uint> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.ZipLow(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Zip2(Vector128<uint> a, Vector128<uint> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.ZipHigh(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Zip1(Vector128<ulong> a, Vector128<ulong> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.ZipLow(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Zip2(Vector128<ulong> a, Vector128<ulong> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.ZipHigh(a, b);

    /// <summary>Four adjacent samples, widened.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Load4<T>(ref T b, int index) where T : unmanaged =>
        Px.Load4(ref Unsafe.Add(ref b, (nint)index));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store4<T>(ref T b, int index, Vector128<int> v) where T : unmanaged =>
        Px.Store4(ref Unsafe.Add(ref b, (nint)index), v);

    /// <summary>Four samples one row apart (a vertical edge's tap where the rows cannot be transposed).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Gather<T>(ref T b, int index, int stride) where T : unmanaged => Vector128.Create(
        Px.Get(Unsafe.Add(ref b, (nint)index)),
        Px.Get(Unsafe.Add(ref b, (nint)(index + stride))),
        Px.Get(Unsafe.Add(ref b, (nint)(index + 2 * stride))),
        Px.Get(Unsafe.Add(ref b, (nint)(index + 3 * stride))));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Scatter<T>(ref T b, int index, int stride, Vector128<int> v) where T : unmanaged
    {
        Unsafe.Add(ref b, (nint)index) = Px.Make<T>(v.GetElement(0));
        Unsafe.Add(ref b, (nint)(index + stride)) = Px.Make<T>(v.GetElement(1));
        Unsafe.Add(ref b, (nint)(index + 2 * stride)) = Px.Make<T>(v.GetElement(2));
        Unsafe.Add(ref b, (nint)(index + 3 * stride)) = Px.Make<T>(v.GetElement(3));
    }
}

