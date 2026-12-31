using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// The symbols of one tile, adapted as they are added (§8.2.6) and arithmetic coded by <see cref="Finish"/>: the inverse
/// of <see cref="Av1SymbolDecoder"/>. Keeping them until the end lets a literal that adapts no CDF (cdef_idx) be decided
/// after the whole frame is reconstructed (<see cref="Patch"/>).
/// </summary>
internal sealed class Av1SymbolEncoder(bool disableCdfUpdate)
{
    // A token holds all the coder needs besides its range: the inverse CDF after and before the symbol in units of
    // 1 / 512 (10 bits each), how many symbols follow it (4 bits), and whether it is the first (there is no "before").
    private uint[] _tokens = new uint[4096];
    private int _count;
    private readonly bool _update = !disableCdfUpdate;
    private const uint First = 1u << 24;

    internal int Count => _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Add(uint token)
    {
        if (_count == _tokens.Length)
            Array.Resize(ref _tokens, _tokens.Length * 2);
        _tokens[_count++] = token;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Token(ReadOnlySpan<ushort> cdf, int symbol)
    {
        int n = cdf.Length - 1;
        uint token = (uint)(32768 - cdf[symbol]) >> Av1Constants.EcProbShift | (uint)(n - symbol - 1) << 20;
        return symbol == 0 ? token | First : token | ((uint)(32768 - cdf[symbol - 1]) >> Av1Constants.EcProbShift) << 10;
    }

    /// <summary>Adds a symbol of a CDF of length N + 1 (the last element is the adaptation count) and adapts the CDF.</summary>
    internal void Symbol(Span<ushort> cdf, int symbol)
    {
        Add(Token(cdf, symbol));
        if (_update)
            Adapt(cdf, symbol);
    }

    /// <summary>Adds a symbol of a CDF made up for it, which does not adapt.</summary>
    internal void SymbolNoUpdate(ReadOnlySpan<ushort> cdf, int symbol) => Add(Token(cdf, symbol));

    private static void Adapt(Span<ushort> cdf, int symbol)
    {
        int n = cdf.Length - 1;
        if (n == 4)
        {
            Av1SymbolDecoder.UpdateCdf4(ref cdf[0], symbol);
            return;
        }
        int count = cdf[n];
        int rate = 3 + (count >> 4) + Math.Min(BitOperations.Log2((uint)n), 2);
        for (int i = 0; i < n - 1; i++)
        {
            int c = cdf[i];
            cdf[i] = (ushort)(i < symbol ? c - (c >> rate) : c + ((32768 - c) >> rate));
        }
        if (count < 32)
            cdf[n] = (ushort)(count + 1);
    }

    /// <summary>An equiprobable bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Bool(int bit) => Add(BoolToken(bit));

    private static uint BoolToken(int bit) => bit != 0 ? 256u << 10 : 256u | 1u << 20 | First;

    internal void Literal(int value, int n)
    {
        for (int i = n - 1; i >= 0; i--)
            Bool((value >> i) & 1);
    }

    /// <summary>Exp-Golomb of x &gt;= 1 (§5.11.39 read_golomb).</summary>
    internal void Golomb(int x)
    {
        int length = BitOperations.Log2((uint)x) + 1;
        Literal(0, length - 1);
        Literal(x, length); // its top bit is the terminating one
    }

    /// <summary>Overwrites the <paramref name="n"/>-bit literal added when <see cref="Count"/> was <paramref name="at"/>.</summary>
    internal void Patch(int at, int value, int n)
    {
        for (int i = 0; i < n; i++)
            _tokens[at + i] = BoolToken((value >> (n - 1 - i)) & 1);
    }

    /// <summary>Codes the tokens, but for those dropped (<see cref="Drop"/>).</summary>
    internal byte[] Finish()
    {
        // The decoder's SymbolValue V is the complement of the bits read, and a symbol narrows it to [cur, prev) of its
        // range, so the bit string B satisfies low <= B < low + range with low growing by range - prev. The window's
        // low 15 bits are not decided yet; the cnt bits above it are, but for a carry.
        ulong low = 0;
        uint range = 1u << 15;
        int cnt = 0;
        byte[] output = new byte[_count / 4 + 32];
        int length = 0;
        foreach (uint token in _tokens.AsSpan(0, _count))
        {
            if (token == Dropped) continue;
            uint r8 = range >> 8;
            uint rest = (token >> 20) & 15;
            uint cur = ((r8 * (token & 1023)) >> 1) + Av1Constants.EcMinProb * rest;
            uint prev = (token & First) != 0 ? range : ((r8 * ((token >> 10) & 1023)) >> 1) + Av1Constants.EcMinProb * (rest + 1);
            low += range - prev;
            range = prev - cur;
            int d = BitOperations.LeadingZeroCount(range) - 16;
            range <<= d;
            low <<= d;
            cnt += d;
            if (cnt >= 32)
            {
                if (output.Length < length + 16)
                    Array.Resize(ref output, output.Length * 2);
                int shift = 15 + cnt - 32;
                Carry(output, length, (int)(low >> (15 + cnt)));
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(length), (uint)(low >> shift));
                length += 4;
                low &= (1UL << shift) - 1;
                cnt -= 32;
            }
        }

        // §8.2.4: the bit after the last symbol's position is one and the rest of the payload is zero. A value of that
        // form lies in [low, low + range), since range >= 2^15.
        low = ((low + 0x3FFF) & ~0x7FFFUL) + 0x4000;
        Carry(output, length, (int)(low >> (15 + cnt)));
        int bits = cnt + 1;
        ulong tail = (low >> 14) & ((1UL << bits) - 1);
        int bytes = (bits + 7) >> 3;
        tail <<= bytes * 8 - bits;
        Array.Resize(ref output, length + bytes);
        for (int i = 0; i < bytes; i++)
            output[length + i] = (byte)(tail >> ((bytes - 1 - i) * 8));
        return output;
    }

    private const uint Dropped = uint.MaxValue;

    /// <summary>Makes <paramref name="n"/> tokens from <paramref name="at"/> code nothing.</summary>
    internal void Drop(int at, int n) => _tokens.AsSpan(at, n).Fill(Dropped);

    /// <summary>Adds a carry to the bytes written. It can be 2: the range has one bit more than the window's undecided part.</summary>
    private static void Carry(byte[] output, int length, int carry)
    {
        for (int i = length - 1; carry != 0; i--)
        {
            carry += output[i];
            output[i] = (byte)carry;
            carry >>= 8;
        }
    }
}
