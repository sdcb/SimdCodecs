using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// AV1 multi-symbol arithmetic entropy decoder (§8.2) using a 64-bit preloaded bit buffer.
/// </summary>
internal ref struct Av1SymbolDecoder
{
    internal readonly ReadOnlySpan<byte> _data;
    // Bytes taken into the window, counting the 0xFF padding read past the end. The bits consumed so far are then
    // 8 * _bytePos - _cnt (the initial 15-bit SymbolValue included), so SymbolMaxBits of §8.2.2 is
    // 8 * size - 8 * _bytePos + _cnt and needs no update per symbol.
    internal int _bytePos;
    internal ulong _dif;         // Bits [63..48] = 16-bit SymbolValue (< SymbolRange <= 65535); bits [47..48-_cnt] = preloaded inverted bits; below = 0.
    internal int _cnt;           // Number of valid preloaded bits below bit 48 (invariant: >= 16 before every decode).
    internal int _symbolRange;
    internal readonly bool _disableCdfUpdate;

    internal Av1SymbolDecoder(ReadOnlySpan<byte> tileBytes, bool disableCdfUpdate)
    {
        _data = tileBytes;
        _disableCdfUpdate = disableCdfUpdate;

        int sz = tileBytes.Length;
        _symbolRange = 1 << 15;

        // Preload first 6 bytes (48 bits) inverted into bits [62..15] (bit 63 = 0 since initial SymbolValue is 15-bit < 32768).
        ulong dif = 0;
        int take = Math.Min(sz, 6);
        for (int i = 0; i < take; i++)
            dif |= (ulong)(byte)(~tileBytes[i]) << (56 - i * 8);
        for (int i = take; i < 6; i++)
            dif |= 0xFFUL << (56 - i * 8);
        _dif = dif >> 1;
        _bytePos = 6;
        _cnt = 33; // 48 - 15 valid preloaded bits in [47..15]; bits [14..0] are 0.
    }

    // Refill never takes the decoder's address, so a decoder copied into a local stays in registers (the coefficient
    // loops rely on it): the four-byte path is inline, and the payload's tail goes through a static method that
    // takes and returns values.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        if (_bytePos <= _data.Length - 4) // false past the end too: _bytePos then exceeds the length
        {
            uint w = ~BinaryPrimitives.ReadUInt32BigEndian(_data.Slice(_bytePos));
            _dif |= (ulong)w << (16 - _cnt);
            _cnt += 32;
            _bytePos += 4;
        }
        else
        {
            (_dif, _cnt, _bytePos) = RefillTail(_data, _dif, _cnt, _bytePos);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ulong Dif, int Cnt, int BytePos) RefillTail(ReadOnlySpan<byte> data, ulong dif, int cnt, int bytePos)
    {
        while (cnt < 16)
        {
            byte b = bytePos < data.Length ? (byte)~data[bytePos] : (byte)0xFF;
            bytePos++;
            dif |= (ulong)b << (40 - cnt);
            cnt += 8;
        }
        return (dif, cnt, bytePos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Renormalize()
    {
        int bits = BitOperations.LeadingZeroCount((uint)_symbolRange) - 16;
        _symbolRange <<= bits;
        _dif <<= bits;
        _cnt -= bits;
        if (_cnt < 16)
            Refill();
    }

    /// <summary>Decodes one binary symbol from a 3-element CDF [p0, 32768, count] (§8.2.6).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReadBoolCdf(scoped Span<ushort> cdf)
    {
        // Indices 0 and 2 only. Every caller passes a 3-element slice (AsSpan(offset, 3) of a CDF table, or ReadSymbol
        // dispatching on Length == 3), so they are in range.
        ref ushort r0 = ref MemoryMarshal.GetReference(cdf);
        int c0 = r0;
        int cur = (((_symbolRange >> 8) * ((32768 - c0) >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift)) + Av1Constants.EcMinProb;
        int val = (int)(_dif >> 48);
        int sym;
        if (val < cur)
        {
            sym = 1;
            _symbolRange = cur;
        }
        else
        {
            sym = 0;
            _symbolRange -= cur;
            _dif -= (ulong)cur << 48;
        }
        Renormalize();

        if (!_disableCdfUpdate)
        {
            int count = Unsafe.Add(ref r0, 2);
            int rate = 4 + (count >> 4);
            r0 = sym == 0
                ? (ushort)(c0 + ((32768 - c0) >> rate))
                : (ushort)(c0 - (c0 >> rate));
            if (count < 32)
                Unsafe.Add(ref r0, 2) = (ushort)(count + 1);
        }
        return sym;
    }

    /// <summary>Decodes one 4-way symbol from a 5-element CDF [p0, p1, p2, 32768, count] (§8.2.6).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReadSymbol4(scoped Span<ushort> cdf)
    {
        // Indices 0 .. 4 only. Every caller passes a 5-element slice (AsSpan(offset, 5), or ReadSymbol dispatching on
        // Length == 5), so they are in range.
        ref ushort r0 = ref MemoryMarshal.GetReference(cdf);
        int rangeShift = _symbolRange >> 8;
        int val = (int)(_dif >> 48);

        int c0 = r0;
        int cur0 = ((rangeShift * ((32768 - c0) >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift)) + 3 * Av1Constants.EcMinProb;
        int sym;
        int prev, cur;
        if (val >= cur0)
        {
            sym = 0;
            prev = _symbolRange;
            cur = cur0;
        }
        else
        {
            int c1 = Unsafe.Add(ref r0, 1);
            int cur1 = ((rangeShift * ((32768 - c1) >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift)) + 2 * Av1Constants.EcMinProb;
            if (val >= cur1)
            {
                sym = 1;
                prev = cur0;
                cur = cur1;
            }
            else
            {
                int c2 = Unsafe.Add(ref r0, 2);
                int cur2 = ((rangeShift * ((32768 - c2) >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift)) + Av1Constants.EcMinProb;
                if (val >= cur2)
                {
                    sym = 2;
                    prev = cur1;
                    cur = cur2;
                }
                else
                {
                    sym = 3;
                    prev = cur2;
                    cur = 0;
                }
            }
        }

        _symbolRange = prev - cur;
        _dif -= (ulong)cur << 48;
        Renormalize();

        if (!_disableCdfUpdate)
            UpdateCdf4(ref r0, sym); // rate 3 + (count >> 4) + min(log2(4), 2)

        return sym;
    }

    /// <summary>
    /// <see cref="ReadSymbol4"/> on decoder state held in the caller's locals (dif, range, cnt, bytePos), for a hot loop
    /// that keeps them in registers; <paramref name="d"/> supplies only the payload on a refill, and gets the state
    /// back from the caller when the loop ends. Same arithmetic, so the same symbols.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Symbol4(ref Av1SymbolDecoder d, ref ulong dif, ref int range, ref int cnt, ref int bytePos, bool update, ref ushort r0)
    {
        int rangeShift = range >> 8;
        int val = (int)(dif >> 48);
        int c0 = r0;
        int cur0 = ((rangeShift * ((32768 - c0) >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift)) + 3 * Av1Constants.EcMinProb;
        int sym, prev, cur;
        if (val >= cur0)
        {
            sym = 0;
            prev = range;
            cur = cur0;
        }
        else
        {
            int c1 = Unsafe.Add(ref r0, 1);
            int cur1 = ((rangeShift * ((32768 - c1) >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift)) + 2 * Av1Constants.EcMinProb;
            if (val >= cur1)
            {
                sym = 1;
                prev = cur0;
                cur = cur1;
            }
            else
            {
                int c2 = Unsafe.Add(ref r0, 2);
                int cur2 = ((rangeShift * ((32768 - c2) >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift)) + Av1Constants.EcMinProb;
                if (val >= cur2)
                {
                    sym = 2;
                    prev = cur1;
                    cur = cur2;
                }
                else
                {
                    sym = 3;
                    prev = cur2;
                    cur = 0;
                }
            }
        }

        int rng = prev - cur;
        ulong df = dif - ((ulong)cur << 48);
        int bits = BitOperations.LeadingZeroCount((uint)rng) - 16;
        range = rng << bits;
        dif = df << bits;
        int ct = cnt - bits;
        if (ct < 16)
        {
            ReadOnlySpan<byte> data = d._data;
            if (bytePos <= data.Length - 4)
            {
                uint w = ~BinaryPrimitives.ReadUInt32BigEndian(data.Slice(bytePos));
                dif |= (ulong)w << (16 - ct);
                ct += 32;
                bytePos += 4;
            }
            else
            {
                (dif, ct, bytePos) = RefillTail(data, dif, ct, bytePos);
            }
        }
        cnt = ct;

        if (update)
            UpdateCdf4(ref r0, sym);
        return sym;
    }

    /// <summary>
    /// The adaptation of a 4-symbol CDF [p0, p1, p2, 32768, count] after symbol sym (§8.2.6), without a branch on sym.
    /// The vector form updates the four probabilities in one register (the fourth, 32768, moves up by 0), leaving the
    /// general-purpose registers to the decoder state of the loop it is inlined into.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdateCdf4(ref ushort r0, int sym)
    {
        int count = Unsafe.Add(ref r0, 4);
        int rate = 5 + (count >> 4);
        if (Vector128.IsHardwareAccelerated)
            UpdateCdf4Vector(ref r0, sym, rate);
        else
            UpdateCdf4Scalar(ref r0, sym, rate);
        Unsafe.Add(ref r0, 4) = (ushort)(count + ((count - 32) >>> 31));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdateCdf4Vector(ref ushort r0, int sym, int rate)
    {
        // Lane i moves toward 32768 when i >= sym and toward 0 below; lanes 4-7 are not stored.
        Vector128<ushort> c = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref r0))).AsUInt16();
        Vector128<ushort> up = c + Vector128.ShiftRightLogical(Vector128.Create((ushort)32768) - c, rate);
        Vector128<ushort> down = c - Vector128.ShiftRightLogical(c, rate);
        Vector128<short> below = Vector128.LessThan(Vector128.Create((short)0, 1, 2, 3, 4, 5, 6, 7), Vector128.Create((short)sym));
        Vector128<ushort> r = Vector128.ConditionalSelect(below.AsUInt16(), down, up);
        Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref r0), r.AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdateCdf4Scalar(ref ushort r0, int sym, int rate)
    {
        int a0 = r0;
        int a1 = Unsafe.Add(ref r0, 1);
        int a2 = Unsafe.Add(ref r0, 2);
        int m0 = -sym >> 31, m1 = (1 - sym) >> 31, m2 = (2 - sym) >> 31;
        int up0 = a0 + ((32768 - a0) >> rate), down0 = a0 - (a0 >> rate);
        int up1 = a1 + ((32768 - a1) >> rate), down1 = a1 - (a1 >> rate);
        int up2 = a2 + ((32768 - a2) >> rate), down2 = a2 - (a2 >> rate);
        r0 = (ushort)(up0 ^ ((up0 ^ down0) & m0));
        Unsafe.Add(ref r0, 1) = (ushort)(up1 ^ ((up1 ^ down1) & m1));
        Unsafe.Add(ref r0, 2) = (ushort)(up2 ^ ((up2 ^ down2) & m2));
    }

    /// <summary>
    /// <see cref="ReadBool"/> on decoder state in the caller's locals (see <see cref="Symbol4"/>). Without a branch on the
    /// bit: a coefficient sign is a coin flip, which a branch mispredicts half the time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Bool(ref Av1SymbolDecoder d, ref ulong dif, ref int range, ref int cnt, ref int bytePos)
    {
        int cur = ((range >> 8) << 7) + 4;
        int m = ((int)(dif >> 48) - cur) >> 31; // -1 when val < cur: bit 1
        int rest = range - cur;
        int rng = rest ^ ((rest ^ cur) & m);
        ulong df = dif - ((ulong)(uint)(cur & ~m) << 48);
        int bits = BitOperations.LeadingZeroCount((uint)rng) - 16;
        range = rng << bits;
        dif = df << bits;
        int ct = cnt - bits;
        if (ct < 16)
        {
            ReadOnlySpan<byte> data = d._data;
            if (bytePos <= data.Length - 4)
            {
                uint w = ~BinaryPrimitives.ReadUInt32BigEndian(data.Slice(bytePos));
                dif |= (ulong)w << (16 - ct);
                ct += 32;
                bytePos += 4;
            }
            else
            {
                (dif, ct, bytePos) = RefillTail(data, dif, ct, bytePos);
            }
        }
        cnt = ct;
        return -m;
    }

    /// <summary>The Golomb-coded remainder of a coefficient level (§5.11.39 read_golomb).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int ReadGolomb()
    {
        int length = 0;
        do
        {
            length++;
            if (length > 20)
                throw new InvalidDataException("AV1 Golomb coefficient overflow.");
        } while (ReadBool() == 0);

        int x = 1;
        for (int i = length - 2; i >= 0; i--)
            x = (x << 1) | ReadBool();
        return x;
    }

    /// <summary>Decodes one symbol using CDF of length N + 1 and updates the CDF (§8.2.6).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReadSymbol(scoped Span<ushort> cdf)
    {
        int n = cdf.Length - 1;
        if (n == 2) return ReadBoolCdf(cdf);
        if (n == 4) return ReadSymbol4(cdf);
        return ReadSymbolGeneral(cdf, n);
    }

    private int ReadSymbolGeneral(scoped Span<ushort> cdf, int n)
    {
        // Every Unsafe.Add below reads index <= n = cdf.Length - 1: the search stops at symbol n - 1 even when the
        // table's cdf[n - 1] is not the 32768 terminator (which ends it there on its own), and the update loops stay
        // below n - 1. n >= 1, since ReadSymbol sends lengths 3 and 5 elsewhere and every CDF has a count slot.
        ref ushort r0 = ref MemoryMarshal.GetReference(cdf);
        int cur = _symbolRange;
        int prev;
        int symbol = -1;
        int rangeShift = _symbolRange >> 8;
        int val = (int)(_dif >> 48);

        do
        {
            symbol++;
            prev = cur;
            int f = 32768 - Unsafe.Add(ref r0, (nint)symbol);
            cur = (rangeShift * (f >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift);
            cur += Av1Constants.EcMinProb * (n - symbol - 1);
        } while (val < cur && symbol < n - 1);

        _symbolRange = prev - cur;
        _dif -= (ulong)cur << 48;
        Renormalize();

        if (!_disableCdfUpdate)
        {
            int count = Unsafe.Add(ref r0, (nint)n);
            int rate = 3 + (count >> 4) + Math.Min(BitOperations.Log2((uint)n), 2);
            int end = Math.Min(symbol, n - 1);
            for (int i = 0; i < end; i++)
            {
                int c = Unsafe.Add(ref r0, (nint)i);
                Unsafe.Add(ref r0, (nint)i) = (ushort)(c - (c >> rate));
            }
            for (int i = symbol; i < n - 1; i++)
            {
                int c = Unsafe.Add(ref r0, (nint)i);
                Unsafe.Add(ref r0, (nint)i) = (ushort)(c + ((32768 - c) >> rate));
            }
            if (count < 32)
                Unsafe.Add(ref r0, (nint)n) = (ushort)(count + 1);
        }

        return symbol;
    }

    /// <summary>Decodes one symbol using a temporary CDF without updating it (e.g., split_or_horz/vert).</summary>
    internal int ReadSymbolNoUpdate(scoped ReadOnlySpan<ushort> cdf)
    {
        // The search reads cdf[0 .. n - 1] only: it stops at symbol n - 1 at the latest.
        int n = cdf.Length - 1;
        if (n < 1)
            throw new ArgumentException("A CDF needs at least one symbol and the count slot.", nameof(cdf));
        ref ushort r0 = ref MemoryMarshal.GetReference(cdf);
        int cur = _symbolRange;
        int prev;
        int symbol = -1;
        int rangeShift = _symbolRange >> 8;
        int val = (int)(_dif >> 48);

        do
        {
            symbol++;
            prev = cur;
            int f = 32768 - Unsafe.Add(ref r0, (nint)symbol);
            cur = (rangeShift * (f >> Av1Constants.EcProbShift)) >> (7 - Av1Constants.EcProbShift);
            cur += Av1Constants.EcMinProb * (n - symbol - 1);
        } while (val < cur && symbol < n - 1);

        _symbolRange = prev - cur;
        _dif -= (ulong)cur << 48;
        Renormalize();
        return symbol;
    }

    /// <summary>Equi-probable boolean (§8.2.3).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReadBool()
    {
        int cur = ((_symbolRange >> 8) << 7) + 4;
        int val = (int)(_dif >> 48);
        if (val < cur)
        {
            _symbolRange = cur;
            Renormalize();
            return 1;
        }
        _symbolRange -= cur;
        _dif -= (ulong)cur << 48;
        Renormalize();
        return 0;
    }

    /// <summary>Equi-probable n-bit literal (§8.2.5).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReadLiteral(int n)
    {
        int x = 0;
        for (int i = 0; i < n; i++)
            x = (x << 1) | ReadBool();
        return x;
    }

    internal void Exit()
    {
        if (8L * _data.Length - 8L * _bytePos + _cnt < -14)
            throw new InvalidDataException("AV1 symbol decoder overran tile payload.");
    }
}
