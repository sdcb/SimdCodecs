using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// Vector128 twin of <see cref="Av1LoopFilter.FilterEdgeScalar"/> over two edge segments of the same filter length at
/// once: the four samples of segment A are 16-bit lanes 0-3, those of segment B lanes 4-7, each with its own limits.
/// Every decision of §7.14.6 (filter mask, hev, flat, flat2) becomes a lane mask, each candidate filter is computed
/// for all lanes with the scalar code's integer operations, and the masks pick per lane what the scalar code would
/// have written. Lanes the mask rejects keep their samples.
/// </summary>
/// <remarks>
/// <para>Sixteen bits hold every intermediate at all bit depths: samples are below 2^12, the mask terms below
/// 2 * 4095 + 2047, the narrow filter's below 3 * 4095 + 2048 in magnitude, and the wide filters' sums, at most
/// 16 * 4095 + 8, are taken modulo 2^16 in unsigned lanes and shifted logically (the true sum is in [0, 65535], so the
/// wrapped one equals it).</para>
/// <para>One instantiation per filter length and direction (type arguments <see cref="Len4"/> .. <see cref="Len16"/>,
/// <see cref="Vertical"/> / <see cref="Horizontal"/>), so the taps are locals and the length tests constants.</para>
/// <para>The two segments must not depend on each other: the caller pairs segments of different rows (vertical edges)
/// or different columns (horizontal edges), which the filter never couples. A vertical edge's segment is read and
/// written as whole rows of its window: 2 columns either side for 4 taps, 4 for 6 and 8 taps, 8 for 16 taps. A 6- or
/// 8-tap edge has transform blocks of at least 8 columns on both sides and a 16-tap one of 16, so no window reaches
/// into the next edge's window either way, and the edges of one row may be taken in any order.</para>
/// </remarks>
internal static partial class Av1LoopFilter
{
    internal interface IFilterLength
    {
        static abstract int Length { get; }
    }

    internal struct Len4 : IFilterLength { public static int Length => 4; }
    internal struct Len6 : IFilterLength { public static int Length => 6; }
    internal struct Len8 : IFilterLength { public static int Length => 8; }
    internal struct Len16 : IFilterLength { public static int Length => 16; }

    internal interface IEdgeDirection
    {
        static abstract bool IsVertical { get; }
    }

    internal struct Vertical : IEdgeDirection { public static bool IsVertical => true; }
    internal struct Horizontal : IEdgeDirection { public static bool IsVertical => false; }

    /// <summary>Whether a vertical edge's rows can be loaded as rows and transposed (else gathered per sample).</summary>
    private static bool CanTranspose => Sse2.IsSupported || AdvSimd.Arm64.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int FilterLength(int filterSize, int plane) => filterSize == 4 ? 4 : plane != 0 ? 6 : filterSize == 8 ? 8 : 16;

    /// <summary>Taps k in [-reach, reach) across the edge, as many as the scalar code may read for that length.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reach(int filterLen) => filterLen == 4 ? 2 : filterLen == 6 ? 3 : filterLen == 8 ? 4 : 7;

    /// <summary>Columns either side of a vertical edge the transpose path reads and writes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Window(int filterLen) => filterLen == 4 ? 2 : filterLen == 16 ? 8 : 4;

    /// <summary>One edge segment through the pair kernel (paired with itself).</summary>
    internal static void FilterEdgeVector<T>(
        T[] buf, int stride, int bitDepth, int plane,
        int x, int y, int limit, int blimit, int thresh, int dx, int dy, int filterSize)
        where T : unmanaged
    {
        int pos = y * stride + x;
        int lim = limit | blimit << 8 | thresh << 16;
        FilterPairVector(buf, stride, bitDepth, plane, dx != 0, pos, lim, filterSize, pos, lim, filterSize);
    }

    /// <summary>
    /// Filters segment A (at sample index <paramref name="posA"/>, limits <paramref name="limA"/> = limit | blimit
    /// &lt;&lt; 8 | thresh &lt;&lt; 16) and segment B the same way; B may be A itself (same index and parameters).
    /// Segments of different filter lengths go one at a time.
    /// </summary>
    internal static void FilterPairVector<T>(
        T[] buf, int stride, int bitDepth, int plane, bool vertical,
        int posA, int limA, int fsA, int posB, int limB, int fsB)
        where T : unmanaged
    {
        int len = FilterLength(fsA, plane);
        if (FilterLength(fsB, plane) != len)
        {
            FilterPairVector(buf, stride, bitDepth, plane, vertical, posA, limA, fsA, posA, limA, fsA);
            FilterPairVector(buf, stride, bitDepth, plane, vertical, posB, limB, fsB, posB, limB, fsB);
            return;
        }

        // One check per segment covers every index the kernel touches: on the transpose path rows
        // [pos - w, pos + w) of rows 0..3, otherwise the extremes are the first lane's tap -reach and the last lane's
        // tap reach - 1. Out of range only for malformed geometry or edges at the plane's ends, which take the
        // bounds-checked scalar path.
        long loOff, hiOff;
        if (vertical && CanTranspose)
        {
            int w = Window(len);
            loOff = -w;
            hiOff = 3L * stride + w - 1;
        }
        else
        {
            int reach = Reach(len);
            int across = vertical ? 1 : stride;
            int along = vertical ? stride : 1;
            loOff = -(long)reach * across;
            hiOff = 3L * along + (long)(reach - 1) * across;
        }
        if (posA + loOff < 0 || posA + hiOff >= buf.Length || posB + loOff < 0 || posB + hiOff >= buf.Length)
        {
            ScalarAt(buf, stride, bitDepth, plane, vertical, posA, limA, fsA);
            if (posB != posA)
                ScalarAt(buf, stride, bitDepth, plane, vertical, posB, limB, fsB);
            return;
        }

        ref T b = ref MemoryMarshal.GetArrayDataReference(buf);
        if (vertical)
        {
            switch (len)
            {
                case 4: Pair<T, Len4, Vertical>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
                case 6: Pair<T, Len6, Vertical>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
                case 8: Pair<T, Len8, Vertical>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
                default: Pair<T, Len16, Vertical>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
            }
        }
        else
        {
            switch (len)
            {
                case 4: Pair<T, Len4, Horizontal>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
                case 6: Pair<T, Len6, Horizontal>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
                case 8: Pair<T, Len8, Horizontal>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
                default: Pair<T, Len16, Horizontal>(ref b, stride, bitDepth, posA, limA, posB, limB); break;
            }
        }
    }

    /// <summary>The scalar filter of one segment given by its sample index.</summary>
    private static void ScalarAt<T>(T[] buf, int stride, int bitDepth, int plane, bool vertical, int pos, int lim, int filterSize)
        where T : unmanaged =>
        FilterEdgeScalar(buf, stride, bitDepth, plane, pos % stride, pos / stride,
            lim & 0xFF, (lim >> 8) & 0xFF, lim >> 16, vertical ? 1 : 0, vertical ? 0 : 1, filterSize);

    /// <summary>
    /// The pair kernel for one filter length and direction; every index it touches was checked by
    /// <see cref="FilterPairVector"/>.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Pair<T, TLen, TDir>(ref T b, int stride, int bitDepth, int posA, int limA, int posB, int limB)
        where T : unmanaged
        where TLen : struct, IFilterLength
        where TDir : struct, IEdgeDirection
    {
        // The length and direction tests below are written as type comparisons, which the JIT folds as it imports
        // the method: the other lengths' code is never compiled (and does not use up the inlining budget).
        Vector128<short> p6 = default, p5 = default, p4 = default, p3 = default, p2 = default, p1, p0;
        Vector128<short> q0, q1, q2 = default, q3 = default, q4 = default, q5 = default, q6 = default;
        Vector128<short> p7 = default, q7 = default; // the 16-tap window's outer columns (read and written back unchanged)

        if (typeof(TDir) == typeof(Vertical) && (Sse2.IsSupported || AdvSimd.Arm64.IsSupported))
        {
            if (typeof(TLen) == typeof(Len4))
            {
                LoadTransposed4(ref b, posA - 2, posB - 2, stride, out p1, out p0, out q0, out q1);
            }
            else if (typeof(TLen) == typeof(Len16))
            {
                LoadTransposed8(ref b, posA - 8, posB - 8, stride, out p7, out p6, out p5, out p4, out p3, out p2, out p1, out p0);
                LoadTransposed8(ref b, posA, posB, stride, out q0, out q1, out q2, out q3, out q4, out q5, out q6, out q7);
            }
            else
            {
                LoadTransposed8(ref b, posA - 4, posB - 4, stride, out p3, out p2, out p1, out p0, out q0, out q1, out q2, out q3);
            }
        }
        else
        {
            p1 = Tap<T, TDir>(ref b, posA, posB, stride, -2);
            p0 = Tap<T, TDir>(ref b, posA, posB, stride, -1);
            q0 = Tap<T, TDir>(ref b, posA, posB, stride, 0);
            q1 = Tap<T, TDir>(ref b, posA, posB, stride, 1);
            if (typeof(TLen) != typeof(Len4))
            {
                p2 = Tap<T, TDir>(ref b, posA, posB, stride, -3);
                q2 = Tap<T, TDir>(ref b, posA, posB, stride, 2);
            }
            if ((typeof(TLen) == typeof(Len8) || typeof(TLen) == typeof(Len16)))
            {
                p3 = Tap<T, TDir>(ref b, posA, posB, stride, -4);
                q3 = Tap<T, TDir>(ref b, posA, posB, stride, 3);
            }
            if (typeof(TLen) == typeof(Len16))
            {
                p6 = Tap<T, TDir>(ref b, posA, posB, stride, -7);
                p5 = Tap<T, TDir>(ref b, posA, posB, stride, -6);
                p4 = Tap<T, TDir>(ref b, posA, posB, stride, -5);
                q4 = Tap<T, TDir>(ref b, posA, posB, stride, 4);
                q5 = Tap<T, TDir>(ref b, posA, posB, stride, 5);
                q6 = Tap<T, TDir>(ref b, posA, posB, stride, 6);
            }
        }

        int bdShift = bitDepth - 8;
        var limitBd = Lanes(limA & 0xFF, limB & 0xFF) << bdShift;
        var m10 = Vector128.Max(Vector128.Abs(p1 - p0), Vector128.Abs(q1 - q0));
        var mask = Vector128.LessThanOrEqual(m10, limitBd)
                 & Vector128.LessThanOrEqual(
                     Vector128.Abs(p0 - q0) * 2 + Vector128.ShiftRightArithmetic(Vector128.Abs(p1 - q1), 1),
                     Lanes((limA >> 8) & 0xFF, (limB >> 8) & 0xFF) << bdShift);
        if (typeof(TLen) != typeof(Len4))
            mask &= Vector128.LessThanOrEqual(Vector128.Max(Vector128.Abs(p2 - p1), Vector128.Abs(q2 - q1)), limitBd);
        if ((typeof(TLen) == typeof(Len8) || typeof(TLen) == typeof(Len16)))
            mask &= Vector128.LessThanOrEqual(Vector128.Max(Vector128.Abs(p3 - p2), Vector128.Abs(q3 - q2)), limitBd);
        if (mask == Vector128<short>.Zero)
            return;

        var hev = Vector128.GreaterThan(m10, Lanes(limA >> 16, limB >> 16) << bdShift);

        // Flat lanes (filter size 8 or more) take a wide filter, the others the narrow one; 16-tap lanes that are also
        // flat2 the 16-tap filter. Every filter computes from the original taps; the results r* start as the
        // originals and take each filter's outputs in its lanes only (the lane sets are disjoint).
        Vector128<short> narrowMask = mask, flat = default, flat2 = default;
        if (typeof(TLen) != typeof(Len4))
        {
            var d = Vector128.Max(m10, Vector128.Max(Vector128.Abs(p2 - p0), Vector128.Abs(q2 - q0)));
            if ((typeof(TLen) == typeof(Len8) || typeof(TLen) == typeof(Len16)))
                d = Vector128.Max(d, Vector128.Max(Vector128.Abs(p3 - p0), Vector128.Abs(q3 - q0)));
            var flatThresh = Vector128.Create((short)(1 << bdShift));
            flat = Vector128.LessThanOrEqual(d, flatThresh) & mask;
            narrowMask = mask & ~flat;
            if (typeof(TLen) == typeof(Len16) && flat != Vector128<short>.Zero)
            {
                var d2 = Vector128.Max(
                    Vector128.Max(Vector128.Abs(p4 - p0), Vector128.Abs(q4 - q0)),
                    Vector128.Max(Vector128.Max(Vector128.Abs(p5 - p0), Vector128.Abs(q5 - q0)),
                                  Vector128.Max(Vector128.Abs(p6 - p0), Vector128.Abs(q6 - q0))));
                flat2 = Vector128.LessThanOrEqual(d2, flatThresh) & flat;
            }
        }

        Vector128<short> rp5 = p5, rp4 = p4, rp3 = p3, rp2 = p2, rp1 = p1, rp0 = p0;
        Vector128<short> rq0 = q0, rq1 = q1, rq2 = q2, rq3 = q3, rq4 = q4, rq5 = q5;

        if (narrowMask != Vector128<short>.Zero)
        {
            // §7.14.6.3 on signed samples (p - half), with Clip3 to the signed range.
            int halfS = 1 << (bitDepth - 1);
            var half = Vector128.Create((short)halfS);
            var min = Vector128.Create((short)-halfS);
            var max = Vector128.Create((short)(halfS - 1));
            var ps1 = p1 - half;
            var ps0 = p0 - half;
            var qs0 = q0 - half;
            var qs1 = q1 - half;
            var filter = hev & Vector128.Min(Vector128.Max(ps1 - qs1, min), max);
            var dq = qs0 - ps0;
            filter = Vector128.Min(Vector128.Max(filter + dq + dq + dq, min), max);
            var filter1 = Vector128.ShiftRightArithmetic(Vector128.Min(filter + Vector128.Create((short)4), max), 3);
            var filter2 = Vector128.ShiftRightArithmetic(Vector128.Min(filter + Vector128.Create((short)3), max), 3);
            var f = Vector128.ShiftRightArithmetic(filter1 + Vector128<short>.One, 1);
            var m2 = narrowMask & ~hev;
            rq0 = Vector128.ConditionalSelect(narrowMask, Vector128.Min(Vector128.Max(qs0 - filter1, min), max) + half, q0);
            rp0 = Vector128.ConditionalSelect(narrowMask, Vector128.Min(Vector128.Max(ps0 + filter2, min), max) + half, p0);
            rq1 = Vector128.ConditionalSelect(m2, Vector128.Min(Vector128.Max(qs1 - f, min), max) + half, q1);
            rp1 = Vector128.ConditionalSelect(m2, Vector128.Min(Vector128.Max(ps1 + f, min), max) + half, p1);
        }

        // The wide filters of §7.14.6.4 written out: output i is Round2 of the taps s[Clip3(-(n + 1), n, i + j)] over
        // j in [-n, n], weight 2 for |j| <= n2 and 1 otherwise. The sums below are those weights collected per tap (the
        // same integers added, modulo 2^16 in unsigned lanes), so they equal the scalar sliding window exactly.
        if (typeof(TLen) == typeof(Len6) && flat != Vector128<short>.Zero)
        {
            // Chroma 6-tap (n = 2, n2 = 1, log2 3): p1..q1.
            Vector128<ushort> up2 = p2.AsUInt16(), up1 = p1.AsUInt16(), up0 = p0.AsUInt16();
            Vector128<ushort> uq0 = q0.AsUInt16(), uq1 = q1.AsUInt16(), uq2 = q2.AsUInt16();
            var r = Vector128.Create((ushort)4);
            rp1 = Vector128.ConditionalSelect(flat, Vector128.ShiftRightLogical(up2 + up2 + up2 + ((up1 + up0) << 1) + uq0 + r, 3).AsInt16(), rp1);
            rp0 = Vector128.ConditionalSelect(flat, Vector128.ShiftRightLogical(up2 + ((up1 + up0 + uq0) << 1) + uq1 + r, 3).AsInt16(), rp0);
            rq0 = Vector128.ConditionalSelect(flat, Vector128.ShiftRightLogical(up1 + ((up0 + uq0 + uq1) << 1) + uq2 + r, 3).AsInt16(), rq0);
            rq1 = Vector128.ConditionalSelect(flat, Vector128.ShiftRightLogical(up0 + ((uq0 + uq1) << 1) + uq2 + uq2 + uq2 + r, 3).AsInt16(), rq1);
        }

        var wide8 = flat & ~flat2;
        if ((typeof(TLen) == typeof(Len8) || typeof(TLen) == typeof(Len16)) && wide8 != Vector128<short>.Zero)
        {
            // Luma 8-tap (n = 3, n2 = 0, log2 3): p2..q2.
            Vector128<ushort> up3 = p3.AsUInt16(), up2 = p2.AsUInt16(), up1 = p1.AsUInt16(), up0 = p0.AsUInt16();
            Vector128<ushort> uq0 = q0.AsUInt16(), uq1 = q1.AsUInt16(), uq2 = q2.AsUInt16(), uq3 = q3.AsUInt16();
            var r = Vector128.Create((ushort)4);
            rp2 = Vector128.ConditionalSelect(wide8, Vector128.ShiftRightLogical(up3 + up3 + up3 + (up2 << 1) + up1 + up0 + uq0 + r, 3).AsInt16(), rp2);
            rp1 = Vector128.ConditionalSelect(wide8, Vector128.ShiftRightLogical(((up3 + up1) << 1) + up2 + up0 + uq0 + uq1 + r, 3).AsInt16(), rp1);
            rp0 = Vector128.ConditionalSelect(wide8, Vector128.ShiftRightLogical(up3 + up2 + up1 + (up0 << 1) + uq0 + uq1 + uq2 + r, 3).AsInt16(), rp0);
            rq0 = Vector128.ConditionalSelect(wide8, Vector128.ShiftRightLogical(up2 + up1 + up0 + (uq0 << 1) + uq1 + uq2 + uq3 + r, 3).AsInt16(), rq0);
            rq1 = Vector128.ConditionalSelect(wide8, Vector128.ShiftRightLogical(up1 + up0 + uq0 + ((uq1 + uq3) << 1) + uq2 + r, 3).AsInt16(), rq1);
            rq2 = Vector128.ConditionalSelect(wide8, Vector128.ShiftRightLogical(up0 + uq0 + uq1 + (uq2 << 1) + uq3 + uq3 + uq3 + r, 3).AsInt16(), rq2);
        }

        if (typeof(TLen) == typeof(Len16) && flat2 != Vector128<short>.Zero)
        {
            // Luma 16-tap (n = 6, n2 = 1, log2 4): p5..q5. sum is the weight-1 window over s[Clip3(-7, 6, i + j)],
            // j in [-6, 6], sliding one tap per output; the weight-2 taps add s[i - 1] + s[i] + s[i + 1] once more.
            Vector128<ushort> up6 = p6.AsUInt16(), up5 = p5.AsUInt16(), up4 = p4.AsUInt16(), up3 = p3.AsUInt16();
            Vector128<ushort> up2 = p2.AsUInt16(), up1 = p1.AsUInt16(), up0 = p0.AsUInt16();
            Vector128<ushort> uq0 = q0.AsUInt16(), uq1 = q1.AsUInt16(), uq2 = q2.AsUInt16(), uq3 = q3.AsUInt16();
            Vector128<ushort> uq4 = q4.AsUInt16(), uq5 = q5.AsUInt16(), uq6 = q6.AsUInt16();
            var sum = (up6 << 2) + (up6 << 1) + up5 + up4 + up3 + up2 + up1 + up0 + uq0 + Vector128.Create((ushort)8); // i = -6: taps -12 .. 0
            rp5 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + up6 + up5 + up4, 4).AsInt16(), rp5);
            sum += uq1 - up6; // i = -5: drops tap -12 (p6), adds 1
            rp4 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + up5 + up4 + up3, 4).AsInt16(), rp4);
            sum += uq2 - up6;
            rp3 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + up4 + up3 + up2, 4).AsInt16(), rp3);
            sum += uq3 - up6;
            rp2 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + up3 + up2 + up1, 4).AsInt16(), rp2);
            sum += uq4 - up6;
            rp1 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + up2 + up1 + up0, 4).AsInt16(), rp1);
            sum += uq5 - up6;
            rp0 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + up1 + up0 + uq0, 4).AsInt16(), rp0);
            sum += uq6 - up6; // i = 0: drops tap -7 (p6), adds 6
            rq0 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + up0 + uq0 + uq1, 4).AsInt16(), rq0);
            sum += uq6 - up5; // i = 1: drops -6, adds 7 -> 6
            rq1 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + uq0 + uq1 + uq2, 4).AsInt16(), rq1);
            sum += uq6 - up4;
            rq2 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + uq1 + uq2 + uq3, 4).AsInt16(), rq2);
            sum += uq6 - up3;
            rq3 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + uq2 + uq3 + uq4, 4).AsInt16(), rq3);
            sum += uq6 - up2;
            rq4 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + uq3 + uq4 + uq5, 4).AsInt16(), rq4);
            sum += uq6 - up1;
            rq5 = Vector128.ConditionalSelect(flat2, Vector128.ShiftRightLogical(sum + uq4 + uq5 + uq6, 4).AsInt16(), rq5);
        }

        if (typeof(TDir) == typeof(Vertical) && (Sse2.IsSupported || AdvSimd.Arm64.IsSupported))
        {
            if (typeof(TLen) == typeof(Len4))
            {
                StoreTransposed4(ref b, posA - 2, posB - 2, stride, rp1, rp0, rq0, rq1);
            }
            else if (typeof(TLen) == typeof(Len16))
            {
                StoreTransposed8(ref b, posA - 8, posB - 8, stride, p7, p6, rp5, rp4, rp3, rp2, rp1, rp0);
                StoreTransposed8(ref b, posA, posB, stride, rq0, rq1, rq2, rq3, rq4, rq5, q6, q7);
            }
            else
            {
                StoreTransposed8(ref b, posA - 4, posB - 4, stride, p3, rp2, rp1, rp0, rq0, rq1, rq2, q3);
            }
            return;
        }

        // Narrow changes p1..q1, the 6-tap filter too, the 8-tap one p2..q2, the 16-tap one p5..q5.
        if (typeof(TDir) == typeof(Vertical))
        {
            Scatter(ref b, posA - 2, posB - 2, stride, rp1);
            Scatter(ref b, posA - 1, posB - 1, stride, rp0);
            Scatter(ref b, posA, posB, stride, rq0);
            Scatter(ref b, posA + 1, posB + 1, stride, rq1);
            if ((typeof(TLen) == typeof(Len8) || typeof(TLen) == typeof(Len16)))
            {
                Scatter(ref b, posA - 3, posB - 3, stride, rp2);
                Scatter(ref b, posA + 2, posB + 2, stride, rq2);
            }
            if (typeof(TLen) == typeof(Len16))
            {
                Scatter(ref b, posA - 6, posB - 6, stride, rp5);
                Scatter(ref b, posA - 5, posB - 5, stride, rp4);
                Scatter(ref b, posA - 4, posB - 4, stride, rp3);
                Scatter(ref b, posA + 3, posB + 3, stride, rq3);
                Scatter(ref b, posA + 4, posB + 4, stride, rq4);
                Scatter(ref b, posA + 5, posB + 5, stride, rq5);
            }
            return;
        }
        StorePair(ref b, posA - 2 * stride, posB - 2 * stride, rp1);
        StorePair(ref b, posA - stride, posB - stride, rp0);
        StorePair(ref b, posA, posB, rq0);
        StorePair(ref b, posA + stride, posB + stride, rq1);
        if ((typeof(TLen) == typeof(Len8) || typeof(TLen) == typeof(Len16)))
        {
            StorePair(ref b, posA - 3 * stride, posB - 3 * stride, rp2);
            StorePair(ref b, posA + 2 * stride, posB + 2 * stride, rq2);
        }
        if (typeof(TLen) == typeof(Len16))
        {
            StorePair(ref b, posA - 6 * stride, posB - 6 * stride, rp5);
            StorePair(ref b, posA - 5 * stride, posB - 5 * stride, rp4);
            StorePair(ref b, posA - 4 * stride, posB - 4 * stride, rp3);
            StorePair(ref b, posA + 3 * stride, posB + 3 * stride, rq3);
            StorePair(ref b, posA + 4 * stride, posB + 4 * stride, rq4);
            StorePair(ref b, posA + 5 * stride, posB + 5 * stride, rq5);
        }
    }

    /// <summary>Lanes 0-3 <paramref name="a"/>, lanes 4-7 <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Lanes(int a, int b) =>
        Vector128.Create((ulong)(ushort)a * 0x0001_0001_0001_0001UL, (ulong)(ushort)b * 0x0001_0001_0001_0001UL).AsInt16();

    /// <summary>Tap k (p0 is k = -1) of both segments: across rows for a horizontal edge, gathered for a vertical one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Tap<T, TDir>(ref T b, int posA, int posB, int stride, int k)
        where T : unmanaged where TDir : struct, IEdgeDirection =>
        typeof(TDir) == typeof(Vertical) ? Gather(ref b, posA + k, posB + k, stride) : LoadPair(ref b, posA + k * stride, posB + k * stride);

    /// <summary>
    /// Four samples of each of segment A's four rows (from <paramref name="ia"/>) and segment B's, transposed: column c
    /// in cc, A's rows in lanes 0-3 and B's in lanes 4-7.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTransposed4<T>(ref T b, int ia, int ib, int stride,
        out Vector128<short> c0, out Vector128<short> c1, out Vector128<short> c2, out Vector128<short> c3)
        where T : unmanaged
    {
        var v0 = LoadPair(ref b, ia, ib).AsUInt16(); // row 0 of A | row 0 of B
        var v1 = LoadPair(ref b, ia + stride, ib + stride).AsUInt16();
        var v2 = LoadPair(ref b, ia + 2 * stride, ib + 2 * stride).AsUInt16();
        var v3 = LoadPair(ref b, ia + 3 * stride, ib + 3 * stride).AsUInt16();
        var a0 = Zip1(v0, v1).AsUInt32(); // A0c0 A1c0 A0c1 A1c1 .. A0c3 A1c3
        var a1 = Zip2(v0, v1).AsUInt32(); // the same of B
        var a2 = Zip1(v2, v3).AsUInt32(); // A2, A3
        var a3 = Zip2(v2, v3).AsUInt32();
        var b0 = Zip1(a0, a2).AsUInt64(); // A rows 0..3 of column 0 | of column 1
        var b1 = Zip2(a0, a2).AsUInt64(); // columns 2, 3
        var b2 = Zip1(a1, a3).AsUInt64(); // B: columns 0, 1
        var b3 = Zip2(a1, a3).AsUInt64();
        c0 = Zip1(b0, b2).AsInt16();
        c1 = Zip2(b0, b2).AsInt16();
        c2 = Zip1(b1, b3).AsInt16();
        c3 = Zip2(b1, b3).AsInt16();
    }

    /// <summary>The inverse of <see cref="LoadTransposed4"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTransposed4<T>(ref T b, int ia, int ib, int stride,
        Vector128<short> c0, Vector128<short> c1, Vector128<short> c2, Vector128<short> c3)
        where T : unmanaged
    {
        var e0 = Zip1(c0.AsUInt16(), c1.AsUInt16()).AsUInt32(); // A0c0 A0c1 A1c0 A1c1 .. A3c0 A3c1
        var e1 = Zip2(c0.AsUInt16(), c1.AsUInt16()).AsUInt32(); // B
        var e2 = Zip1(c2.AsUInt16(), c3.AsUInt16()).AsUInt32(); // A: columns 2, 3
        var e3 = Zip2(c2.AsUInt16(), c3.AsUInt16()).AsUInt32();
        var f0 = Zip1(e0, e2).AsUInt64(); // row A0 | row A1
        var f1 = Zip2(e0, e2).AsUInt64(); // A2 | A3
        var f2 = Zip1(e1, e3).AsUInt64(); // B0 | B1
        var f3 = Zip2(e1, e3).AsUInt64(); // B2 | B3
        // Row i of A with row i of B: lanes 0-3 to ia + i * stride, 4-7 to ib + i * stride.
        StorePair(ref b, ia, ib, Zip1(f0, f2).AsInt16());
        StorePair(ref b, ia + stride, ib + stride, Zip2(f0, f2).AsInt16());
        StorePair(ref b, ia + 2 * stride, ib + 2 * stride, Zip1(f1, f3).AsInt16());
        StorePair(ref b, ia + 3 * stride, ib + 3 * stride, Zip2(f1, f3).AsInt16());
    }

    /// <summary>
    /// Eight columns of segment A's four rows (from <paramref name="ia"/>) and segment B's four rows: column c in cc,
    /// A's rows in lanes 0-3 and B's in lanes 4-7.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTransposed8<T>(ref T b, int ia, int ib, int stride,
        out Vector128<short> c0, out Vector128<short> c1, out Vector128<short> c2, out Vector128<short> c3,
        out Vector128<short> c4, out Vector128<short> c5, out Vector128<short> c6, out Vector128<short> c7)
        where T : unmanaged
    {
        Transpose8x8(
            Row8(ref b, ia), Row8(ref b, ia + stride), Row8(ref b, ia + 2 * stride), Row8(ref b, ia + 3 * stride),
            Row8(ref b, ib), Row8(ref b, ib + stride), Row8(ref b, ib + 2 * stride), Row8(ref b, ib + 3 * stride),
            out c0, out c1, out c2, out c3, out c4, out c5, out c6, out c7);
    }

    /// <summary>The inverse of <see cref="LoadTransposed8"/> (B after A, so a segment paired with itself writes the same values twice).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTransposed8<T>(ref T b, int ia, int ib, int stride,
        Vector128<short> c0, Vector128<short> c1, Vector128<short> c2, Vector128<short> c3,
        Vector128<short> c4, Vector128<short> c5, Vector128<short> c6, Vector128<short> c7)
        where T : unmanaged
    {
        Transpose8x8(c0, c1, c2, c3, c4, c5, c6, c7,
            out var a0, out var a1, out var a2, out var a3, out var b0, out var b1, out var b2, out var b3);
        // Samples are in [0, 2^bitDepth), so a byte plane's narrowing is exact.
        SetRow8(ref b, ia, a0);
        SetRow8(ref b, ia + stride, a1);
        SetRow8(ref b, ia + 2 * stride, a2);
        SetRow8(ref b, ia + 3 * stride, a3);
        SetRow8(ref b, ib, b0);
        SetRow8(ref b, ib + stride, b1);
        SetRow8(ref b, ib + 2 * stride, b2);
        SetRow8(ref b, ib + 3 * stride, b3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row8<T>(ref T b, int index) where T : unmanaged =>
        Px.Load8U16(ref Unsafe.Add(ref b, (nint)index)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetRow8<T>(ref T b, int index, Vector128<short> v) where T : unmanaged =>
        Px.Store8U16(ref Unsafe.Add(ref b, (nint)index), v.AsUInt16());

    /// <summary>Output c lane i = input row i lane c, by the 16-, 32- and 64-bit interleave stages.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8(
        Vector128<short> s0, Vector128<short> s1, Vector128<short> s2, Vector128<short> s3,
        Vector128<short> s4, Vector128<short> s5, Vector128<short> s6, Vector128<short> s7,
        out Vector128<short> c0, out Vector128<short> c1, out Vector128<short> c2, out Vector128<short> c3,
        out Vector128<short> c4, out Vector128<short> c5, out Vector128<short> c6, out Vector128<short> c7)
    {
        var a0 = Zip1(s0.AsUInt16(), s1.AsUInt16()).AsUInt32(); // r0c0 r1c0 r0c1 r1c1 r0c2 r1c2 r0c3 r1c3
        var a1 = Zip2(s0.AsUInt16(), s1.AsUInt16()).AsUInt32(); // columns 4..7
        var a2 = Zip1(s2.AsUInt16(), s3.AsUInt16()).AsUInt32();
        var a3 = Zip2(s2.AsUInt16(), s3.AsUInt16()).AsUInt32();
        var a4 = Zip1(s4.AsUInt16(), s5.AsUInt16()).AsUInt32();
        var a5 = Zip2(s4.AsUInt16(), s5.AsUInt16()).AsUInt32();
        var a6 = Zip1(s6.AsUInt16(), s7.AsUInt16()).AsUInt32();
        var a7 = Zip2(s6.AsUInt16(), s7.AsUInt16()).AsUInt32();
        var b0 = Zip1(a0, a2).AsUInt64(); // rows 0..3 of column 0 | of column 1
        var b1 = Zip2(a0, a2).AsUInt64(); // columns 2, 3
        var b2 = Zip1(a1, a3).AsUInt64(); // columns 4, 5
        var b3 = Zip2(a1, a3).AsUInt64(); // columns 6, 7
        var b4 = Zip1(a4, a6).AsUInt64(); // rows 4..7 likewise
        var b5 = Zip2(a4, a6).AsUInt64();
        var b6 = Zip1(a5, a7).AsUInt64();
        var b7 = Zip2(a5, a7).AsUInt64();
        c0 = Zip1(b0, b4).AsInt16();
        c1 = Zip2(b0, b4).AsInt16();
        c2 = Zip1(b1, b5).AsInt16();
        c3 = Zip2(b1, b5).AsInt16();
        c4 = Zip1(b2, b6).AsInt16();
        c5 = Zip2(b2, b6).AsInt16();
        c6 = Zip1(b3, b7).AsInt16();
        c7 = Zip2(b3, b7).AsInt16();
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

    /// <summary>Four adjacent samples at <paramref name="ia"/> (lanes 0-3) and four at <paramref name="ib"/> (lanes 4-7).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LoadPair<T>(ref T b, int ia, int ib) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
        {
            ulong lo = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ia)));
            ulong hi = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ib)));
            return Vector128.WidenLower(Vector128.CreateScalarUnsafe(lo | hi << 32).AsByte()).AsInt16();
        }
        return Vector128.Create(
            Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ia))),
            Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ib)))).AsInt16();
    }

    /// <summary>The inverse of <see cref="LoadPair"/> (B after A, so a segment paired with itself writes the same values twice).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePair<T>(ref T b, int ia, int ib, Vector128<short> v) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
        {
            ulong n = Vector128.Narrow(v.AsUInt16(), v.AsUInt16()).AsUInt64().ToScalar();
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ia)), (uint)n);
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ib)), (uint)(n >> 32));
            return;
        }
        Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ia)), v.AsUInt64().ToScalar());
        Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref b, (nint)ib)), v.AsUInt64().GetElement(1));
    }

    /// <summary>Four samples one row apart from each segment (a vertical edge's tap where rows cannot be transposed).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Gather<T>(ref T b, int ia, int ib, int stride) where T : unmanaged => Vector128.Create(
        (short)Px.Get(Unsafe.Add(ref b, (nint)ia)),
        (short)Px.Get(Unsafe.Add(ref b, (nint)(ia + stride))),
        (short)Px.Get(Unsafe.Add(ref b, (nint)(ia + 2 * stride))),
        (short)Px.Get(Unsafe.Add(ref b, (nint)(ia + 3 * stride))),
        (short)Px.Get(Unsafe.Add(ref b, (nint)ib)),
        (short)Px.Get(Unsafe.Add(ref b, (nint)(ib + stride))),
        (short)Px.Get(Unsafe.Add(ref b, (nint)(ib + 2 * stride))),
        (short)Px.Get(Unsafe.Add(ref b, (nint)(ib + 3 * stride))));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Scatter<T>(ref T b, int ia, int ib, int stride, Vector128<short> v) where T : unmanaged
    {
        for (int i = 0; i < 4; i++)
            Unsafe.Add(ref b, (nint)(ia + i * stride)) = Px.Make<T>(v.GetElement(i));
        for (int i = 0; i < 4; i++)
            Unsafe.Add(ref b, (nint)(ib + i * stride)) = Px.Make<T>(v.GetElement(i + 4));
    }
}
