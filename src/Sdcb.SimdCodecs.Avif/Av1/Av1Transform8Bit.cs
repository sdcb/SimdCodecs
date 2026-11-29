using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// The inverse transform of 8-bit content in 16-bit lanes, for the common 8x8 and 16x16 blocks of DCT and ADST
/// (no flips, not lossless): the twin of <see cref="Av1Transform"/>'s row and column passes with the same output.
/// </summary>
/// <remarks>
/// <para>At bit depth 8 both clamp ranges of §7.13.3 are 16 bits (rows 8 + 8, columns max(8 + 6, 16)), so every value
/// the scalar butterflies store fits a 16-bit lane and their clamp is signed saturation: a rotation is
/// <c>pmaddwd</c> on interleaved pairs (each product sum below 2^28), the rounding shift, and a saturating pack; an
/// add / subtract stage is <c>paddsw</c> / <c>psubsw</c>. The dequantized inputs are clamped to 16 bits as well.
/// Round2 by the row shift (1, 2) and the column shift (4) is <c>pmulhrsw</c> by 2^(15 - shift), which computes
/// (a * 2^(15 - shift) + 2^14) &gt;&gt; 15 = (a + 2^(shift - 1)) &gt;&gt; shift exactly.</para>
/// <para>The ADST output negates odd points. The scalar negation of -32768 gives 32768, which the saturating negation
/// here gives as 32767; the next step is always one of those rounding shifts, and Round2(32768, s) = Round2(32767, s)
/// for every s from 1 to 15, so the outputs agree.</para>
/// <para>Dequantization (§7.12.3) is fused in: for these sizes the denominator is 1, so a coefficient c becomes
/// sign(c) * ((|c| * q) &amp; 0xFFFFFF) clamped to 16 bits. Only the low 24 bits of the product survive the mask, and
/// they depend only on the low bits of the factors, so the wrapping 32-bit product gives the scalar 64-bit result;
/// <c>psignd</c> applies the sign (and keeps zero), and the saturating pack is the clamp.</para>
/// <para>Code layout: a row pass holds one point per register with the block's rows in the lanes (the rows are loaded
/// and transposed); its outputs are transposed back so the column pass holds one row per register with the columns
/// in the lanes, and adds its output to the prediction row by row. The butterfly networks below the kernels are
/// generated from the scalar reference's index sequence for n = 3 and 4.</para>
/// </remarks>
internal static class Av1Transform8Bit
{
    [InlineArray(8)]
    private struct Block8
    {
        private Vector128<short> _e0;
    }

    [InlineArray(16)]
    private struct Block16
    {
        private Vector128<short> _e0;
    }

    [InlineArray(16)]
    private struct Block16W
    {
        private Vector256<short> _e0;
    }

    /// <summary>Whether this machine runs the 8x8 kernel (SSE4.1: <c>pmulld</c> for the dequantization, SSSE3 below it).</summary>
    internal static bool Supports8x8 => Sse41.IsSupported;

    /// <summary>Whether this machine runs the 16x16 kernel (AVX2: its column pass takes 16 columns per register).</summary>
    internal static bool Supports16x16 => Avx2.IsSupported;

    /// <summary>
    /// Inverse transform of an 8x8 block of 8-bit content (row and column kinds DCT or ADST) from its quantized
    /// coefficients (row-major), dequantized with <paramref name="dcQ"/> / <paramref name="acQ"/> and, if
    /// <paramref name="qm"/> is not empty, the quantizer matrix; added to the plane at (x, y).
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void Reconstruct8x8<T>(int rowKind, int colKind, ReadOnlySpan<int> quant, int dcQ, int acQ,
        ReadOnlySpan<byte> qm, T[] planeBuf, int stride, int x, int y) where T : unmanaged
    {
        // quant (and qm) reads stay below 64; plane rows y .. y + 7, columns x .. x + 7.
        if (quant.Length < 64 || (!qm.IsEmpty && qm.Length < 64) || x < 0 || y < 0
            || (long)(y + 7) * stride + x + 8 > planeBuf.Length)
            throw new InvalidDataException("AV1 transform block lies outside its buffers.");

        ref int qc = ref MemoryMarshal.GetReference(quant);
        ref byte m = ref MemoryMarshal.GetReference(qm);
        bool useQm = !qm.IsEmpty;
        var vAc = Vector128.Create(acQ);
        Unsafe.SkipInit(out Block8 v);
        for (int r = 0; r < 8; r++)
            v[r] = Dequant8(ref qc, ref m, useQm, r * 8, r == 0 ? vAc.WithElement(0, dcQ) : vAc);
        Transpose8x8(ref v[0], ref v[0]);

        if (rowKind == Av1Transform.KindDct) Dct8(ref v); else Adst8(ref v);
        var rowRound = Vector128.Create((short)(1 << 14)); // Round2(, 1)
        for (int k = 0; k < 8; k++)
            v[k] = Ssse3.MultiplyHighRoundScale(v[k], rowRound);

        Transpose8x8(ref v[0], ref v[0]);
        if (colKind == Av1Transform.KindDct) Dct8(ref v); else Adst8(ref v);

        var colRound = Vector128.Create((short)(1 << 11)); // Round2(, 4)
        var max = Vector128.Create((short)255);
        ref T dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(planeBuf), (nint)y * stride + x);
        for (int r = 0; r < 8; r++)
        {
            ref T row = ref Unsafe.Add(ref dst, (nint)r * stride);
            var res = Ssse3.MultiplyHighRoundScale(v[r], colRound);
            // |res| <= 2048 and the prediction is in [0, 255]: the sum fits, then clamps to the sample range.
            var sum = Px.Load8U16(ref row).AsInt16() + res;
            Px.Store8U16(ref row, Vector128.Min(Vector128.Max(sum, Vector128<short>.Zero), max).AsUInt16());
        }
    }

    /// <summary>
    /// Inverse transform of a 16x16 block of 8-bit content (row and column kinds DCT or ADST) from its quantized
    /// coefficients (row-major), dequantized as in <see cref="Reconstruct8x8"/>; added to the plane at (x, y).
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void Reconstruct16x16<T>(int rowKind, int colKind, ReadOnlySpan<int> quant, int dcQ, int acQ,
        ReadOnlySpan<byte> qm, T[] planeBuf, int stride, int x, int y) where T : unmanaged
    {
        // quant (and qm) reads stay below 256; plane rows y .. y + 15, columns x .. x + 15.
        if (quant.Length < 256 || (!qm.IsEmpty && qm.Length < 256) || x < 0 || y < 0
            || (long)(y + 15) * stride + x + 16 > planeBuf.Length)
            throw new InvalidDataException("AV1 transform block lies outside its buffers.");

        ref int qc = ref MemoryMarshal.GetReference(quant);
        ref byte m = ref MemoryMarshal.GetReference(qm);
        bool useQm = !qm.IsEmpty;
        var vAc = Vector128.Create(acQ);
        // Rows 0..7 into lo, rows 8..15 into hi: columns 0..7 of each row in [0..7], columns 8..15 in [8..15].
        Unsafe.SkipInit(out Block16 lo);
        Unsafe.SkipInit(out Block16 hi);
        var anyLo = Vector128<short>.Zero;
        var anyHi = Vector128<short>.Zero;
        for (int r = 0; r < 8; r++)
        {
            int idx = r * 16;
            lo[r] = Dequant8(ref qc, ref m, useQm, idx, r == 0 ? vAc.WithElement(0, dcQ) : vAc);
            lo[r + 8] = Dequant8(ref qc, ref m, useQm, idx + 8, vAc);
            hi[r] = Dequant8(ref qc, ref m, useQm, idx + 128, vAc);
            hi[r + 8] = Dequant8(ref qc, ref m, useQm, idx + 136, vAc);
            anyLo |= lo[r] | lo[r + 8];
            anyHi |= hi[r] | hi[r + 8];
        }

        // The row pass, one point per register with the rows in the lanes: rows 0..7 alone if 8..15 are zero (they
        // transform to zero), else all 16 rows in 256-bit registers (rows 0..7 in the lower half, 8..15 in the upper).
        Unsafe.SkipInit(out Block16W rows); // the row pass's output, one row of 16 columns per register
        Transpose8x8(ref lo[0], ref lo[0]);
        Transpose8x8(ref lo[8], ref lo[8]);
        if (anyHi == Vector128<short>.Zero)
        {
            if (anyLo == Vector128<short>.Zero)
                return; // no residual
            if (rowKind == Av1Transform.KindDct) Dct16(ref lo); else Adst16(ref lo);
            var rowRound = Vector128.Create((short)(1 << 13)); // Round2(, 2)
            for (int k = 0; k < 16; k++)
                lo[k] = Ssse3.MultiplyHighRoundScale(lo[k], rowRound);
            for (int r = 8; r < 16; r++)
                rows[r] = Vector256<short>.Zero;
        }
        else
        {
            Transpose8x8(ref hi[0], ref hi[0]);
            Transpose8x8(ref hi[8], ref hi[8]);
            for (int k = 0; k < 16; k++)
                rows[k] = Vector256.Create(lo[k], hi[k]);
            if (rowKind == Av1Transform.KindDct) Dct16W(ref rows); else Adst16W(ref rows);
            var rowRound = Vector256.Create((short)(1 << 13)); // Round2(, 2)
            for (int k = 0; k < 16; k++)
            {
                var t = Avx2.MultiplyHighRoundScale(rows[k], rowRound);
                lo[k] = t.GetLower();
                hi[k] = t.GetUpper();
            }
            // Back to rows: output columns 0..7 of rows 8..15 from hi[0..7], columns 8..15 from hi[8..15].
            Transpose8x8(ref hi[0], ref hi[0]);
            Transpose8x8(ref hi[8], ref hi[8]);
            for (int r = 0; r < 8; r++)
                rows[8 + r] = Vector256.Create(hi[r], hi[r + 8]);
        }
        Transpose8x8(ref lo[0], ref lo[0]);
        Transpose8x8(ref lo[8], ref lo[8]);
        for (int r = 0; r < 8; r++)
            rows[r] = Vector256.Create(lo[r], lo[r + 8]);

        if (colKind == Av1Transform.KindDct) Dct16W(ref rows); else Adst16W(ref rows);

        var colRound = Vector256.Create((short)(1 << 11)); // Round2(, 4)
        var max = Vector256.Create((short)255);
        ref T dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(planeBuf), (nint)y * stride + x);
        for (int r = 0; r < 16; r++)
        {
            ref T row = ref Unsafe.Add(ref dst, (nint)r * stride);
            var res = Avx2.MultiplyHighRoundScale(rows[r], colRound);
            var sum = Px.Load16U16V256(ref row).AsInt16() + res;
            Px.Store16U16V256(ref row, Vector256.Min(Vector256.Max(sum, Vector256<short>.Zero), max).AsUInt16());
        }
    }

    /// <summary>Quantizer-matrix weights index .. index + 3 as 32-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> QmLanes(ref byte m, int index) =>
        Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref m, (nint)index))).AsByte());

    /// <summary>
    /// Coefficients index .. index + 7 dequantized (§7.12.3, denominator 1) and clamped to 16 bits; q holds the
    /// quantizer of the first four (the DC one in lane 0 for the block's first coefficients), the AC one otherwise.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Dequant8(ref int qc, ref byte m, bool useQm, int index, Vector128<int> q)
    {
        var c0 = Vector128.LoadUnsafe(ref qc, (nuint)index);
        var c1 = Vector128.LoadUnsafe(ref qc, (nuint)(index + 4));
        if ((c0 | c1) == Vector128<int>.Zero)
            return Vector128<short>.Zero;
        var q1 = Vector128.Create(q.GetElement(1)); // the AC quantizer
        if (useQm)
        {
            var round = Vector128.Create(16);
            q = Vector128.ShiftRightArithmetic(q * QmLanes(ref m, index) + round, 5);
            q1 = Vector128.ShiftRightArithmetic(q1 * QmLanes(ref m, (index + 4)) + round, 5);
        }
        var mask = Vector128.Create(0xFFFFFF);
        var d0 = Ssse3.Sign(Sse41.MultiplyLow(Ssse3.Abs(c0).AsInt32(), q) & mask, c0);
        var d1 = Ssse3.Sign(Sse41.MultiplyLow(Ssse3.Abs(c1).AsInt32(), q1) & mask, c1);
        return Sse2.PackSignedSaturate(d0, d1);
    }

    /// <summary>Transposes the 8x8 block of 16-bit lanes at <paramref name="src"/> into <paramref name="dst"/> (may be the same).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8(ref Vector128<short> src, ref Vector128<short> dst)
    {
        var a0 = Sse2.UnpackLow(src, Unsafe.Add(ref src, 1)).AsInt32();  // r0c0 r1c0 r0c1 r1c1 .. r0c3 r1c3
        var a1 = Sse2.UnpackHigh(src, Unsafe.Add(ref src, 1)).AsInt32(); // columns 4..7
        var a2 = Sse2.UnpackLow(Unsafe.Add(ref src, 2), Unsafe.Add(ref src, 3)).AsInt32();
        var a3 = Sse2.UnpackHigh(Unsafe.Add(ref src, 2), Unsafe.Add(ref src, 3)).AsInt32();
        var a4 = Sse2.UnpackLow(Unsafe.Add(ref src, 4), Unsafe.Add(ref src, 5)).AsInt32();
        var a5 = Sse2.UnpackHigh(Unsafe.Add(ref src, 4), Unsafe.Add(ref src, 5)).AsInt32();
        var a6 = Sse2.UnpackLow(Unsafe.Add(ref src, 6), Unsafe.Add(ref src, 7)).AsInt32();
        var a7 = Sse2.UnpackHigh(Unsafe.Add(ref src, 6), Unsafe.Add(ref src, 7)).AsInt32();
        var b0 = Sse2.UnpackLow(a0, a2).AsInt64();  // rows 0..3 of column 0 | of column 1
        var b1 = Sse2.UnpackHigh(a0, a2).AsInt64(); // columns 2, 3
        var b2 = Sse2.UnpackLow(a1, a3).AsInt64();  // columns 4, 5
        var b3 = Sse2.UnpackHigh(a1, a3).AsInt64(); // columns 6, 7
        var b4 = Sse2.UnpackLow(a4, a6).AsInt64();  // rows 4..7 likewise
        var b5 = Sse2.UnpackHigh(a4, a6).AsInt64();
        var b6 = Sse2.UnpackLow(a5, a7).AsInt64();
        var b7 = Sse2.UnpackHigh(a5, a7).AsInt64();
        dst = Sse2.UnpackLow(b0, b4).AsInt16();
        Unsafe.Add(ref dst, 1) = Sse2.UnpackHigh(b0, b4).AsInt16();
        Unsafe.Add(ref dst, 2) = Sse2.UnpackLow(b1, b5).AsInt16();
        Unsafe.Add(ref dst, 3) = Sse2.UnpackHigh(b1, b5).AsInt16();
        Unsafe.Add(ref dst, 4) = Sse2.UnpackLow(b2, b6).AsInt16();
        Unsafe.Add(ref dst, 5) = Sse2.UnpackHigh(b2, b6).AsInt16();
        Unsafe.Add(ref dst, 6) = Sse2.UnpackLow(b3, b7).AsInt16();
        Unsafe.Add(ref dst, 7) = Sse2.UnpackHigh(b3, b7).AsInt16();
    }

    // ----- Butterflies -----

    /// <summary>
    /// The rotation of §7.13.2.1 (B with flip 0): x = Round2(a * c - b * s, 12), y = Round2(a * s + b * c, 12), each
    /// saturated to 16 bits (the scalar clamp at bit depth 8).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void B(Vector128<short> a, Vector128<short> b, int c, int s, out Vector128<short> x, out Vector128<short> y)
    {
        var lo = Sse2.UnpackLow(a, b);
        var hi = Sse2.UnpackHigh(a, b);
        var kx = Vector128.Create((c & 0xFFFF) | (-s << 16)).AsInt16(); // (c, -s) per pair
        var ky = Vector128.Create((s & 0xFFFF) | (c << 16)).AsInt16();  // (s, c)
        var r = Vector128.Create(2048);
        x = Sse2.PackSignedSaturate(
            Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(lo, kx) + r, 12),
            Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(hi, kx) + r, 12));
        y = Sse2.PackSignedSaturate(
            Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(lo, ky) + r, 12),
            Sse2.ShiftRightArithmetic(Sse2.MultiplyAddAdjacent(hi, ky) + r, 12));
    }

    /// <summary>The add / subtract stage of §7.13.2.1 (H with flip 0), saturated to 16 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void H(Vector128<short> a, Vector128<short> b, out Vector128<short> sum, out Vector128<short> diff)
    {
        sum = Sse2.AddSaturate(a, b);
        diff = Sse2.SubtractSaturate(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Neg(Vector128<short> a) => Sse2.SubtractSaturate(Vector128<short>.Zero, a);

    /// <summary>The 256-bit <see cref="B(Vector128{short}, Vector128{short}, int, int, out Vector128{short}, out Vector128{short})"/> (unpack and pack both work within 128-bit halves, so the lanes keep their order).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void B(Vector256<short> a, Vector256<short> b, int c, int s, out Vector256<short> x, out Vector256<short> y)
    {
        var lo = Avx2.UnpackLow(a, b);
        var hi = Avx2.UnpackHigh(a, b);
        var kx = Vector256.Create((c & 0xFFFF) | (-s << 16)).AsInt16();
        var ky = Vector256.Create((s & 0xFFFF) | (c << 16)).AsInt16();
        var r = Vector256.Create(2048);
        x = Avx2.PackSignedSaturate(
            Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(lo, kx) + r, 12),
            Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(hi, kx) + r, 12));
        y = Avx2.PackSignedSaturate(
            Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(lo, ky) + r, 12),
            Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(hi, ky) + r, 12));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void H(Vector256<short> a, Vector256<short> b, out Vector256<short> sum, out Vector256<short> diff)
    {
        sum = Avx2.AddSaturate(a, b);
        diff = Avx2.SubtractSaturate(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Neg(Vector256<short> a) => Avx2.SubtractSaturate(Vector256<short>.Zero, a);

    // ----- Butterfly networks (generated from the scalar reference's index sequence) -----

    /// <summary>Inverse DCT8 (§7.13.2.3) of the 8 points v[0..7], 8 lanes each.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Dct8(ref Block8 v)
    {
        var t0 = v[0];
        var t1 = v[4];
        var t2 = v[2];
        var t3 = v[6];
        var t4 = v[1];
        var t5 = v[5];
        var t6 = v[3];
        var t7 = v[7];
        B(t4, t7, 799, 4017, out t4, out t7);
        B(t5, t6, 3406, 2276, out t5, out t6);
        B(t0, t1, 2896, 2896, out t1, out t0);
        B(t2, t3, 1567, 3784, out t2, out t3);
        H(t4, t5, out t4, out t5);
        H(t7, t6, out t7, out t6);
        H(t0, t3, out t0, out t3);
        H(t1, t2, out t1, out t2);
        B(t6, t5, 2896, 2896, out t5, out t6);
        H(t0, t7, out t0, out t7);
        H(t1, t6, out t1, out t6);
        H(t2, t5, out t2, out t5);
        H(t3, t4, out t3, out t4);
        v[0] = t0;
        v[1] = t1;
        v[2] = t2;
        v[3] = t3;
        v[4] = t4;
        v[5] = t5;
        v[6] = t6;
        v[7] = t7;
    }

    /// <summary>Inverse ADST8 (§7.13.2.6) of the 8 points v[0..7], 8 lanes each.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Adst8(ref Block8 v)
    {
        var t0 = v[7];
        var t1 = v[0];
        var t2 = v[5];
        var t3 = v[2];
        var t4 = v[3];
        var t5 = v[4];
        var t6 = v[1];
        var t7 = v[6];
        B(t0, t1, 401, 4076, out t1, out t0);
        B(t2, t3, 1931, 3612, out t3, out t2);
        B(t4, t5, 3166, 2598, out t5, out t4);
        B(t6, t7, 3920, 1189, out t7, out t6);
        H(t0, t4, out t0, out t4);
        H(t1, t5, out t1, out t5);
        H(t2, t6, out t2, out t6);
        H(t3, t7, out t3, out t7);
        B(t4, t5, 1567, 3784, out t5, out t4);
        B(t7, t6, 3784, 1567, out t6, out t7);
        H(t0, t2, out t0, out t2);
        H(t1, t3, out t1, out t3);
        H(t4, t6, out t4, out t6);
        H(t5, t7, out t5, out t7);
        B(t2, t3, 2896, 2896, out t3, out t2);
        B(t6, t7, 2896, 2896, out t7, out t6);
        v[0] = t0;
        v[1] = Neg(t4);
        v[2] = t6;
        v[3] = Neg(t2);
        v[4] = t3;
        v[5] = Neg(t7);
        v[6] = t5;
        v[7] = Neg(t1);
    }

    /// <summary>Inverse DCT16 of the 16 points v[0..15], 8 lanes each.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Dct16(ref Block16 v)
    {
        var t0 = v[0];
        var t1 = v[8];
        var t2 = v[4];
        var t3 = v[12];
        var t4 = v[2];
        var t5 = v[10];
        var t6 = v[6];
        var t7 = v[14];
        var t8 = v[1];
        var t9 = v[9];
        var t10 = v[5];
        var t11 = v[13];
        var t12 = v[3];
        var t13 = v[11];
        var t14 = v[7];
        var t15 = v[15];
        B(t8, t15, 401, 4076, out t8, out t15);
        B(t9, t14, 3166, 2598, out t9, out t14);
        B(t10, t13, 1931, 3612, out t10, out t13);
        B(t11, t12, 3920, 1189, out t11, out t12);
        B(t4, t7, 799, 4017, out t4, out t7);
        B(t5, t6, 3406, 2276, out t5, out t6);
        H(t8, t9, out t8, out t9);
        H(t11, t10, out t11, out t10);
        H(t12, t13, out t12, out t13);
        H(t15, t14, out t15, out t14);
        B(t0, t1, 2896, 2896, out t1, out t0);
        B(t2, t3, 1567, 3784, out t2, out t3);
        H(t4, t5, out t4, out t5);
        H(t7, t6, out t7, out t6);
        B(t14, t9, 1567, 3784, out t9, out t14);
        B(t13, t10, -3784, 1567, out t10, out t13);
        H(t0, t3, out t0, out t3);
        H(t1, t2, out t1, out t2);
        B(t6, t5, 2896, 2896, out t5, out t6);
        H(t8, t11, out t8, out t11);
        H(t9, t10, out t9, out t10);
        H(t15, t12, out t15, out t12);
        H(t14, t13, out t14, out t13);
        H(t0, t7, out t0, out t7);
        H(t1, t6, out t1, out t6);
        H(t2, t5, out t2, out t5);
        H(t3, t4, out t3, out t4);
        B(t13, t10, 2896, 2896, out t10, out t13);
        B(t12, t11, 2896, 2896, out t11, out t12);
        H(t0, t15, out t0, out t15);
        H(t1, t14, out t1, out t14);
        H(t2, t13, out t2, out t13);
        H(t3, t12, out t3, out t12);
        H(t4, t11, out t4, out t11);
        H(t5, t10, out t5, out t10);
        H(t6, t9, out t6, out t9);
        H(t7, t8, out t7, out t8);
        v[0] = t0;
        v[1] = t1;
        v[2] = t2;
        v[3] = t3;
        v[4] = t4;
        v[5] = t5;
        v[6] = t6;
        v[7] = t7;
        v[8] = t8;
        v[9] = t9;
        v[10] = t10;
        v[11] = t11;
        v[12] = t12;
        v[13] = t13;
        v[14] = t14;
        v[15] = t15;
    }

    /// <summary>Inverse ADST16 of the 16 points v[0..15], 8 lanes each.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Adst16(ref Block16 v)
    {
        var t0 = v[15];
        var t1 = v[0];
        var t2 = v[13];
        var t3 = v[2];
        var t4 = v[11];
        var t5 = v[4];
        var t6 = v[9];
        var t7 = v[6];
        var t8 = v[7];
        var t9 = v[8];
        var t10 = v[5];
        var t11 = v[10];
        var t12 = v[3];
        var t13 = v[12];
        var t14 = v[1];
        var t15 = v[14];
        B(t0, t1, 201, 4091, out t1, out t0);
        B(t2, t3, 995, 3973, out t3, out t2);
        B(t4, t5, 1751, 3703, out t5, out t4);
        B(t6, t7, 2440, 3290, out t7, out t6);
        B(t8, t9, 3035, 2751, out t9, out t8);
        B(t10, t11, 3513, 2106, out t11, out t10);
        B(t12, t13, 3857, 1380, out t13, out t12);
        B(t14, t15, 4052, 601, out t15, out t14);
        H(t0, t8, out t0, out t8);
        H(t1, t9, out t1, out t9);
        H(t2, t10, out t2, out t10);
        H(t3, t11, out t3, out t11);
        H(t4, t12, out t4, out t12);
        H(t5, t13, out t5, out t13);
        H(t6, t14, out t6, out t14);
        H(t7, t15, out t7, out t15);
        B(t8, t9, 799, 4017, out t9, out t8);
        B(t13, t12, 4017, 799, out t12, out t13);
        B(t10, t11, 3406, 2276, out t11, out t10);
        B(t15, t14, 2276, 3406, out t14, out t15);
        H(t0, t4, out t0, out t4);
        H(t1, t5, out t1, out t5);
        H(t2, t6, out t2, out t6);
        H(t3, t7, out t3, out t7);
        H(t8, t12, out t8, out t12);
        H(t9, t13, out t9, out t13);
        H(t10, t14, out t10, out t14);
        H(t11, t15, out t11, out t15);
        B(t4, t5, 1567, 3784, out t5, out t4);
        B(t7, t6, 3784, 1567, out t6, out t7);
        B(t12, t13, 1567, 3784, out t13, out t12);
        B(t15, t14, 3784, 1567, out t14, out t15);
        H(t0, t2, out t0, out t2);
        H(t1, t3, out t1, out t3);
        H(t4, t6, out t4, out t6);
        H(t5, t7, out t5, out t7);
        H(t8, t10, out t8, out t10);
        H(t9, t11, out t9, out t11);
        H(t12, t14, out t12, out t14);
        H(t13, t15, out t13, out t15);
        B(t2, t3, 2896, 2896, out t3, out t2);
        B(t6, t7, 2896, 2896, out t7, out t6);
        B(t10, t11, 2896, 2896, out t11, out t10);
        B(t14, t15, 2896, 2896, out t15, out t14);
        v[0] = t0;
        v[1] = Neg(t8);
        v[2] = t12;
        v[3] = Neg(t4);
        v[4] = t6;
        v[5] = Neg(t14);
        v[6] = t10;
        v[7] = Neg(t2);
        v[8] = t3;
        v[9] = Neg(t11);
        v[10] = t15;
        v[11] = Neg(t7);
        v[12] = t5;
        v[13] = Neg(t13);
        v[14] = t9;
        v[15] = Neg(t1);
    }

    /// <summary>Inverse DCT16 of the 16 points v[0..15], 16 lanes each.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Dct16W(ref Block16W v)
    {
        var t0 = v[0];
        var t1 = v[8];
        var t2 = v[4];
        var t3 = v[12];
        var t4 = v[2];
        var t5 = v[10];
        var t6 = v[6];
        var t7 = v[14];
        var t8 = v[1];
        var t9 = v[9];
        var t10 = v[5];
        var t11 = v[13];
        var t12 = v[3];
        var t13 = v[11];
        var t14 = v[7];
        var t15 = v[15];
        B(t8, t15, 401, 4076, out t8, out t15);
        B(t9, t14, 3166, 2598, out t9, out t14);
        B(t10, t13, 1931, 3612, out t10, out t13);
        B(t11, t12, 3920, 1189, out t11, out t12);
        B(t4, t7, 799, 4017, out t4, out t7);
        B(t5, t6, 3406, 2276, out t5, out t6);
        H(t8, t9, out t8, out t9);
        H(t11, t10, out t11, out t10);
        H(t12, t13, out t12, out t13);
        H(t15, t14, out t15, out t14);
        B(t0, t1, 2896, 2896, out t1, out t0);
        B(t2, t3, 1567, 3784, out t2, out t3);
        H(t4, t5, out t4, out t5);
        H(t7, t6, out t7, out t6);
        B(t14, t9, 1567, 3784, out t9, out t14);
        B(t13, t10, -3784, 1567, out t10, out t13);
        H(t0, t3, out t0, out t3);
        H(t1, t2, out t1, out t2);
        B(t6, t5, 2896, 2896, out t5, out t6);
        H(t8, t11, out t8, out t11);
        H(t9, t10, out t9, out t10);
        H(t15, t12, out t15, out t12);
        H(t14, t13, out t14, out t13);
        H(t0, t7, out t0, out t7);
        H(t1, t6, out t1, out t6);
        H(t2, t5, out t2, out t5);
        H(t3, t4, out t3, out t4);
        B(t13, t10, 2896, 2896, out t10, out t13);
        B(t12, t11, 2896, 2896, out t11, out t12);
        H(t0, t15, out t0, out t15);
        H(t1, t14, out t1, out t14);
        H(t2, t13, out t2, out t13);
        H(t3, t12, out t3, out t12);
        H(t4, t11, out t4, out t11);
        H(t5, t10, out t5, out t10);
        H(t6, t9, out t6, out t9);
        H(t7, t8, out t7, out t8);
        v[0] = t0;
        v[1] = t1;
        v[2] = t2;
        v[3] = t3;
        v[4] = t4;
        v[5] = t5;
        v[6] = t6;
        v[7] = t7;
        v[8] = t8;
        v[9] = t9;
        v[10] = t10;
        v[11] = t11;
        v[12] = t12;
        v[13] = t13;
        v[14] = t14;
        v[15] = t15;
    }

    /// <summary>Inverse ADST16 of the 16 points v[0..15], 16 lanes each.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Adst16W(ref Block16W v)
    {
        var t0 = v[15];
        var t1 = v[0];
        var t2 = v[13];
        var t3 = v[2];
        var t4 = v[11];
        var t5 = v[4];
        var t6 = v[9];
        var t7 = v[6];
        var t8 = v[7];
        var t9 = v[8];
        var t10 = v[5];
        var t11 = v[10];
        var t12 = v[3];
        var t13 = v[12];
        var t14 = v[1];
        var t15 = v[14];
        B(t0, t1, 201, 4091, out t1, out t0);
        B(t2, t3, 995, 3973, out t3, out t2);
        B(t4, t5, 1751, 3703, out t5, out t4);
        B(t6, t7, 2440, 3290, out t7, out t6);
        B(t8, t9, 3035, 2751, out t9, out t8);
        B(t10, t11, 3513, 2106, out t11, out t10);
        B(t12, t13, 3857, 1380, out t13, out t12);
        B(t14, t15, 4052, 601, out t15, out t14);
        H(t0, t8, out t0, out t8);
        H(t1, t9, out t1, out t9);
        H(t2, t10, out t2, out t10);
        H(t3, t11, out t3, out t11);
        H(t4, t12, out t4, out t12);
        H(t5, t13, out t5, out t13);
        H(t6, t14, out t6, out t14);
        H(t7, t15, out t7, out t15);
        B(t8, t9, 799, 4017, out t9, out t8);
        B(t13, t12, 4017, 799, out t12, out t13);
        B(t10, t11, 3406, 2276, out t11, out t10);
        B(t15, t14, 2276, 3406, out t14, out t15);
        H(t0, t4, out t0, out t4);
        H(t1, t5, out t1, out t5);
        H(t2, t6, out t2, out t6);
        H(t3, t7, out t3, out t7);
        H(t8, t12, out t8, out t12);
        H(t9, t13, out t9, out t13);
        H(t10, t14, out t10, out t14);
        H(t11, t15, out t11, out t15);
        B(t4, t5, 1567, 3784, out t5, out t4);
        B(t7, t6, 3784, 1567, out t6, out t7);
        B(t12, t13, 1567, 3784, out t13, out t12);
        B(t15, t14, 3784, 1567, out t14, out t15);
        H(t0, t2, out t0, out t2);
        H(t1, t3, out t1, out t3);
        H(t4, t6, out t4, out t6);
        H(t5, t7, out t5, out t7);
        H(t8, t10, out t8, out t10);
        H(t9, t11, out t9, out t11);
        H(t12, t14, out t12, out t14);
        H(t13, t15, out t13, out t15);
        B(t2, t3, 2896, 2896, out t3, out t2);
        B(t6, t7, 2896, 2896, out t7, out t6);
        B(t10, t11, 2896, 2896, out t11, out t10);
        B(t14, t15, 2896, 2896, out t15, out t14);
        v[0] = t0;
        v[1] = Neg(t8);
        v[2] = t12;
        v[3] = Neg(t4);
        v[4] = t6;
        v[5] = Neg(t14);
        v[6] = t10;
        v[7] = Neg(t2);
        v[8] = t3;
        v[9] = Neg(t11);
        v[10] = t15;
        v[11] = Neg(t7);
        v[12] = t5;
        v[13] = Neg(t13);
        v[14] = t9;
        v[15] = Neg(t1);
    }
}
