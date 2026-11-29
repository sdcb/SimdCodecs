using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// Sample storage of decoded planes: <see cref="byte"/> for 8-bit sequences, <see cref="ushort"/> for 10- and 12-bit
/// ones. Pixel code is generic over the sample type <c>T</c> (one of the two, constrained <c>unmanaged</c>); the JIT
/// compiles each instantiation apart and folds the <c>typeof(T)</c> tests below, so the helpers cost what the
/// hand-written byte or ushort code would.
/// </summary>
/// <remarks>
/// Values handed to the narrowing helpers (<see cref="Make{T}"/>, the stores) are samples already clamped to
/// [0, 2^bitDepth - 1]; for a byte plane that is [0, 255], so the narrowing keeps them exactly. Arithmetic stays in
/// <see cref="int"/> as before: only the storage width changes.
/// </remarks>
internal static class Px
{
    /// <summary>Whether <typeparamref name="T"/> is the 8-bit sample type.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Is8<T>() where T : unmanaged => typeof(T) == typeof(byte);

    /// <summary>Checks that <typeparamref name="T"/> is a sample type (byte or ushort); for entry points.</summary>
    internal static void Check<T>() where T : unmanaged
    {
        if (typeof(T) != typeof(byte) && typeof(T) != typeof(ushort))
            throw new NotSupportedException($"{typeof(T)} is not an AV1 sample type.");
    }

    /// <summary>The sample's value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Get<T>(T v) where T : unmanaged =>
        typeof(T) == typeof(byte) ? Unsafe.BitCast<T, byte>(v) : Unsafe.BitCast<T, ushort>(v);

    /// <summary>A sample of value <paramref name="v"/> (in range for the plane).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T Make<T>(int v) where T : unmanaged =>
        typeof(T) == typeof(byte) ? Unsafe.BitCast<byte, T>((byte)v) : Unsafe.BitCast<ushort, T>((ushort)v);

    // ----- Widening loads into 32-bit lanes; narrowing stores of clamped 32-bit lanes -----

    /// <summary>4 samples from <paramref name="p"/> into 32-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<int> Load4<T>(ref T p) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
        {
            var b = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.As<T, byte>(ref p))).AsByte();
            return Vector128.WidenLower(Vector128.WidenLower(b)).AsInt32();
        }
        var w = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref p))).AsUInt16();
        return Vector128.WidenLower(w).AsInt32();
    }

    /// <summary>Stores 4 clamped 32-bit lanes as samples at <paramref name="p"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Store4<T>(ref T p, Vector128<int> v) where T : unmanaged
    {
        Vector128<ushort> w = Vector128.Narrow(v.AsUInt32(), v.AsUInt32());
        if (typeof(T) == typeof(byte))
        {
            Vector128<byte> b = Vector128.Narrow(w, w);
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref p), b.AsUInt32().ToScalar());
        }
        else
        {
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref p), w.AsUInt64().ToScalar());
        }
    }

    /// <summary>8 samples from <paramref name="p"/> into 32-bit lanes (AVX2 only).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<int> Load8V256<T>(ref T p) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
            return Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref p))).AsByte());
        return Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.As<T, ushort>(ref p)));
    }

    /// <summary>Stores 8 clamped 32-bit lanes as samples at <paramref name="p"/> (AVX2 only).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Store8V256<T>(ref T p, Vector256<int> v) where T : unmanaged
    {
        Vector256<ushort> packed = Avx2.PackUnsignedSaturate(v, v);
        Vector128<ushort> w = Avx2.Permute4x64(packed.AsUInt64(), 0b11_01_10_00).GetLower().AsUInt16();
        if (typeof(T) == typeof(byte))
        {
            Vector128<byte> b = Sse2.PackUnsignedSaturate(w.AsInt16(), w.AsInt16());
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref p), b.AsUInt64().ToScalar());
        }
        else
        {
            w.StoreUnsafe(ref Unsafe.As<T, ushort>(ref p));
        }
    }

    // ----- 16-bit lanes -----

    /// <summary>8 samples from <paramref name="p"/> into 16-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<ushort> Load8U16<T>(ref T p) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
            return Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref p))).AsByte());
        return Vector128.LoadUnsafe(ref Unsafe.As<T, ushort>(ref p));
    }

    /// <summary>Stores 8 16-bit lanes (samples in range for the plane) at <paramref name="p"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Store8U16<T>(ref T p, Vector128<ushort> v) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
            Unsafe.WriteUnaligned(ref Unsafe.As<T, byte>(ref p), Vector128.Narrow(v, v).AsUInt64().ToScalar());
        else
            v.StoreUnsafe(ref Unsafe.As<T, ushort>(ref p));
    }

    /// <summary>16 samples from <paramref name="p"/> into 16-bit lanes (AVX2 only).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<ushort> Load16U16V256<T>(ref T p) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
            return Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref Unsafe.As<T, byte>(ref p))).AsUInt16();
        return Vector256.LoadUnsafe(ref Unsafe.As<T, ushort>(ref p));
    }

    /// <summary>Stores 16 16-bit lanes (samples in range for the plane) at <paramref name="p"/> (AVX2 only).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Store16U16V256<T>(ref T p, Vector256<ushort> v) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
        {
            Vector256<byte> b = Avx2.PackUnsignedSaturate(v.AsInt16(), v.AsInt16()); // per 128-bit half: 0-7 twice | 8-15 twice
            Vector128<byte> lo = Avx2.Permute4x64(b.AsUInt64(), 0b11_01_10_00).GetLower().AsByte();
            lo.StoreUnsafe(ref Unsafe.As<T, byte>(ref p));
        }
        else
        {
            v.StoreUnsafe(ref Unsafe.As<T, ushort>(ref p));
        }
    }
}
