namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>MSB-first bit writer for AV1 OBU and frame headers: the inverse of <see cref="Av1BitReader"/> (§4.10).</summary>
internal sealed class Av1BitWriter
{
    private byte[] _buf = new byte[256];
    private int _bits;

    /// <summary>The bytes written; the last one zero-padded.</summary>
    internal ReadOnlySpan<byte> Bytes => _buf.AsSpan(0, (_bits + 7) >> 3);

    internal void Bits(uint value, int n)
    {
        for (int i = n - 1; i >= 0; i--)
        {
            int at = _bits >> 3;
            if (at == _buf.Length)
                Array.Resize(ref _buf, _buf.Length * 2);
            if (((value >> i) & 1) != 0)
                _buf[at] |= (byte)(0x80 >> (_bits & 7));
            _bits++;
        }
    }

    internal void Bits(int value, int n) => Bits((uint)value, n);

    internal void Flag(bool value) => Bits(value ? 1u : 0u, 1);

    /// <summary>su(n): two's complement in n bits.</summary>
    internal void Su(int value, int n) => Bits((uint)value & ((1u << n) - 1), n);

    /// <summary>trailing_bits(): a one, then zeros to the byte boundary.</summary>
    internal void TrailingBits()
    {
        Flag(true);
        while ((_bits & 7) != 0)
            Flag(false);
    }

    /// <summary>Appends an OBU with a size field (§5.3) to <paramref name="output"/>.</summary>
    internal static void WriteObu(List<byte> output, int type, params ReadOnlySpan<byte[]> payload)
    {
        output.Add((byte)(type << 3 | 2)); // no extension, has_size_field
        long size = 0;
        foreach (byte[] part in payload)
            size += part.Length;
        do
        {
            byte b = (byte)(size & 0x7F);
            size >>= 7;
            output.Add(size != 0 ? (byte)(b | 0x80) : b);
        } while (size != 0);
        foreach (byte[] part in payload)
            output.AddRange(part);
    }
}
