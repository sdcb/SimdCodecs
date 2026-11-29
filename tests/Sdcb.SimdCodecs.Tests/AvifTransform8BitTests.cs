using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The 16-bit-lane inverse transform of 8-bit content (<see cref="Av1Transform8Bit"/>) against the scalar dequantizer,
/// row pass and column pass it replaces: 8x8 and 16x16, every DCT / ADST combination, with and without a quantizer
/// matrix, from typical coefficients to ones whose products overflow the 24-bit mask and dequantized values beyond 16
/// bits (where the scalar clamps and the saturating lanes must agree), on byte and ushort planes.
/// </summary>
public sealed class AvifTransform8BitTests
{
    public static TheoryData<int, int, int> Cases()
    {
        var data = new TheoryData<int, int, int>();
        foreach (int n in new[] { 8, 16 })
            foreach (int rowKind in new[] { Av1Transform.KindDct, Av1Transform.KindAdst })
                foreach (int colKind in new[] { Av1Transform.KindDct, Av1Transform.KindAdst })
                    data.Add(n, rowKind, colKind);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Kernel_EqualsScalarPasses(int n, int rowKind, int colKind)
    {
        if (n == 8 ? !Av1Transform8Bit.Supports8x8 : !Av1Transform8Bit.Supports16x16)
            return;
        var rng = new Random(n * 100 + rowKind * 10 + colKind);
        int log2 = n == 8 ? 3 : 4;
        int rowShift = n == 8 ? 1 : 2;
        const int stride = 40, x = 5, y = 3;
        for (int trial = 0; trial < 3000; trial++)
        {
            int rows = 1 + rng.Next(n); // rows past this one stay zero
            int mode = trial % 5;
            var quant = new int[n * n];
            for (int i = 0; i < rows * n; i++)
            {
                quant[i] = mode switch
                {
                    0 => rng.Next(-40000, 40001),                         // dequantized far past 16 bits
                    1 => rng.Next(4) == 0 ? rng.Next(-(1 << 20), 1 << 20) : 0, // products past the 24-bit mask
                    2 => rng.Next(-30, 31),                               // typical
                    3 => rng.Next(8) == 0 ? rng.Next(-400, 401) : 0,
                    _ => i == 0 ? rng.Next(-2000, 2001) : 0,              // DC only
                };
            }
            int dcQ = rng.Next(4, 1337), acQ = rng.Next(4, 1828);
            byte[]? qm = rng.Next(3) == 0 ? new byte[n * n] : null;
            if (qm is not null)
                for (int i = 0; i < qm.Length; i++)
                    qm[i] = (byte)rng.Next(32, 256);
            var plane = new byte[stride * (y + n + 2)];
            rng.NextBytes(plane);
            string what = $"{n}x{n} row={rowKind} col={colKind} rows={rows} mode={mode} qm={qm is not null} trial={trial}";

            var expected = Array.ConvertAll(plane, b => (ushort)b);
            var dq = new int[n * n];
            int activeRows = Av1Transform.DequantScalar(quant, dq, n, n, dcQ, acQ, qm, qm is not null, 1, -32768, 32767);
            if (activeRows > 0)
            {
                var res = new int[n * n];
                Av1Transform.RowPassScalar(dq, res, n, n, activeRows, n, rowKind, log2, false, rowShift, 16, -32768, 32767);
                Av1Transform.ColPassAndAddScalar(res, expected, stride, x, y, n, n, colKind, log2, 4, 16, false, false, 255);
            }

            var actual8 = (byte[])plane.Clone();
            var actual16 = Array.ConvertAll(plane, b => (ushort)b);
            if (n == 8)
            {
                Av1Transform8Bit.Reconstruct8x8(rowKind, colKind, quant, dcQ, acQ, qm, actual8, stride, x, y);
                Av1Transform8Bit.Reconstruct8x8(rowKind, colKind, quant, dcQ, acQ, qm, actual16, stride, x, y);
            }
            else
            {
                Av1Transform8Bit.Reconstruct16x16(rowKind, colKind, quant, dcQ, acQ, qm, actual8, stride, x, y);
                Av1Transform8Bit.Reconstruct16x16(rowKind, colKind, quant, dcQ, acQ, qm, actual16, stride, x, y);
            }
            actual16.ShouldBe(expected, "ushort plane " + what);
            Array.ConvertAll(actual8, b => (ushort)b).ShouldBe(expected, "byte plane " + what);
        }
    }
}
