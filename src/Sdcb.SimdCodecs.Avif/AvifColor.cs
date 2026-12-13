using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Sdcb.SimdCodecs.Avif.Av1;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>
/// YCbCr / monochrome + optional alpha → RGBA8 conversion for decoded AVIF images.
/// Uses exact fixed-point integer arithmetic (matching the repo's frozen conversion model).
/// </summary>
/// <remarks>
/// The matrix coefficients follow ITU-T H.273 (07/2024), Table 4: KR / KB for 1, 4 to 7 and 9, derived from the colour
/// primaries (equations 39 to 44) for 12; GBR for 0 (equations 48 to 50), YCgCo for 8 (inverse equations 54 to 57: AV1
/// codes luma and chroma at one bit depth) and YCgCo-Re / YCgCo-Ro for 16 / 17 (inverse equations 62 to 65, the RGB
/// bit depth 2 / 1 below the coded one, equations 24 / 25). 2 (unspecified) and the reserved values take BT.601's.
/// The constant-luminance and nonlinear systems (10, 11, 13, 14, 15) are not supported: converting them is an
/// <see cref="InvalidDataException"/>, as it is for libavif, rather than a quietly wrong colour.
/// </remarks>
internal static class AvifColor
{
    /// <summary>How a <see cref="Coefficients"/> set turns samples into R, G, B.</summary>
    internal enum MatrixKind : byte
    {
        /// <summary>Y + KR / KB chroma terms: the row kernels' formula.</summary>
        YCbCr,
        /// <summary>G = Y, B = Cb, R = Cr (matrix 0).</summary>
        Identity,
        /// <summary>YCgCo (matrix 8).</summary>
        YCgCo,
        /// <summary>The lifting YCgCo-R (matrices 16 and 17).</summary>
        YCgCoR,
    }

    /// <summary>
    /// Fixed-point conversion constants (16 fraction bits). For <see cref="MatrixKind.YCbCr"/>: <c>Y</c> scales luma
    /// above <c>YOffset</c>, the four chroma terms scale Cb / Cr around <c>COffset</c>. For the other kinds the R, G, B
    /// integers (at most <c>RgbMax</c>) come first, and <c>Y</c> / <c>YOffset</c> scale each of them to the output.
    /// </summary>
    internal readonly record struct Coefficients(
        int YOffset, int COffset, int Y, int CrR, int CbG, int CrG, int CbB, MatrixKind Kind = MatrixKind.YCbCr, int RgbMax = 0)
    {
        internal bool Identity => Kind == MatrixKind.Identity;
        /// <summary>Whether the row kernels apply; the other kinds convert pixel by pixel.</summary>
        internal bool RowKernels => Kind == MatrixKind.YCbCr;
    }

    /// <summary>The 16-bit output's constants: as <see cref="Coefficients"/>, with 14 fraction bits.</summary>
    internal readonly record struct Coefficients16(
        int YOffset, int COffset, int Y, int CrR, int CbG, int CrG, int CbB, MatrixKind Kind = MatrixKind.YCbCr, int RgbMax = 0)
    {
        internal bool Identity => Kind == MatrixKind.Identity;
        internal bool RowKernels => Kind == MatrixKind.YCbCr;
    }

    private readonly record struct Setup(
        int YOffset, int COffset, double YMul, double CrR, double CbG, double CrG, double CbB, MatrixKind Kind, int RgbMax);

    internal static Coefficients For(int matrixCoefficients, bool fullRange, int bitDepth, int colourPrimaries = 2)
    {
        var s = Derive(matrixCoefficients, fullRange, bitDepth, colourPrimaries, 255.0);
        return new Coefficients(s.YOffset, s.COffset, Fixed(s.YMul), Fixed(s.CrR), Fixed(s.CbG), Fixed(s.CrG), Fixed(s.CbB), s.Kind, s.RgbMax);
    }

    internal static Coefficients16 For16(int matrixCoefficients, bool fullRange, int bitDepth, int colourPrimaries = 2)
    {
        var s = Derive(matrixCoefficients, fullRange, bitDepth, colourPrimaries, 65535.0);
        return new Coefficients16(s.YOffset, s.COffset, Fixed16(s.YMul), Fixed16(s.CrR), Fixed16(s.CbG), Fixed16(s.CrG), Fixed16(s.CbB), s.Kind, s.RgbMax);
    }

    private static Setup Derive(int matrixCoefficients, bool fullRange, int bitDepth, int colourPrimaries, double outMax)
    {
        var kind = matrixCoefficients switch
        {
            0 => MatrixKind.Identity,
            8 => MatrixKind.YCgCo,
            16 or 17 => MatrixKind.YCgCoR,
            10 or 11 or 13 or 14 or 15 => throw new InvalidDataException(
                $"AVIF matrix_coefficients {matrixCoefficients} (a constant-luminance or nonlinear system) is not supported."),
            _ => MatrixKind.YCbCr,
        };

        if (kind != MatrixKind.YCbCr)
        {
            // R, G, B integers at the RGB bit depth (H.273 equations 23 to 25), scaled like luma (equations 27 to 35).
            int rgbDepth = matrixCoefficients switch { 16 => bitDepth - 2, 17 => bitDepth - 1, _ => bitDepth };
            if (rgbDepth < 1 || (!fullRange && rgbDepth < 8))
                throw new InvalidDataException($"AVIF matrix_coefficients {matrixCoefficients} at {bitDepth} bits ({(fullRange ? "full" : "limited")} range) is not supported.");
            int rgbMax = (1 << rgbDepth) - 1;
            double mul = fullRange ? outMax / rgbMax : outMax / (219 << (rgbDepth - 8));
            int off = fullRange ? 0 : 16 << (rgbDepth - 8);
            int cOff = kind == MatrixKind.Identity ? off : 1 << (bitDepth - 1);
            return new Setup(off, cOff, mul, 0, 0, 0, 0, kind, rgbMax);
        }

        int scale = 1 << (bitDepth - 8);
        double yMul, cMul;
        int yOffset;
        if (fullRange)
        {
            yMul = cMul = outMax / ((1 << bitDepth) - 1);
            yOffset = 0;
        }
        else
        {
            yMul = outMax / (219 * scale);
            cMul = outMax / (224 * scale);
            yOffset = 16 * scale;
        }
        int cOffset = 1 << (bitDepth - 1);

        var (kr, kb) = matrixCoefficients switch
        {
            1 => (0.2126, 0.0722),
            4 => (0.30, 0.11),
            7 => (0.212, 0.087),
            9 => (0.2627, 0.0593),
            12 => ChromaticityDerived(colourPrimaries),
            _ => (0.299, 0.114),
        };
        double kg = 1.0 - kr - kb;
        return new Setup(yOffset, cOffset, yMul,
            2 * (1 - kr) * cMul,
            2 * kb * (1 - kb) / kg * cMul,
            2 * kr * (1 - kr) / kg * cMul,
            2 * (1 - kb) * cMul,
            MatrixKind.YCbCr, 0);
    }

    /// <summary>
    /// KR and KB of the chromaticity-derived matrix (H.273 equations 39 to 44) from the red, green, blue and white
    /// chromaticities of <paramref name="colourPrimaries"/> (Table 2); unspecified or reserved primaries take BT.709's.
    /// </summary>
    internal static (double Kr, double Kb) ChromaticityDerived(int colourPrimaries)
    {
        // (xR, yR, xG, yG, xB, yB, xW, yW)
        var (xR, yR, xG, yG, xB, yB, xW, yW) = colourPrimaries switch
        {
            4 => (0.67, 0.33, 0.21, 0.71, 0.14, 0.08, 0.310, 0.316),
            5 => (0.64, 0.33, 0.29, 0.60, 0.15, 0.06, 0.3127, 0.3290),
            6 or 7 => (0.630, 0.340, 0.310, 0.595, 0.155, 0.070, 0.3127, 0.3290),
            8 => (0.681, 0.319, 0.243, 0.692, 0.145, 0.049, 0.310, 0.316),
            9 => (0.708, 0.292, 0.170, 0.797, 0.131, 0.046, 0.3127, 0.3290),
            10 => (1.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0 / 3, 1.0 / 3),
            11 => (0.680, 0.320, 0.265, 0.690, 0.150, 0.060, 0.314, 0.351),
            12 => (0.680, 0.320, 0.265, 0.690, 0.150, 0.060, 0.3127, 0.3290),
            22 => (0.630, 0.340, 0.295, 0.605, 0.155, 0.077, 0.3127, 0.3290),
            _ => (0.640, 0.330, 0.300, 0.600, 0.150, 0.060, 0.3127, 0.3290),
        };
        double zR = 1 - (xR + yR), zG = 1 - (xG + yG), zB = 1 - (xB + yB), zW = 1 - (xW + yW);
        double denominator = yW * (xR * (yG * zB - yB * zG) + xG * (yB * zR - yR * zB) + xB * (yR * zG - yG * zR));
        double kr = yR * (xW * (yG * zB - yB * zG) + yW * (xB * zG - xG * zB) + zW * (xG * yB - xB * yG)) / denominator;
        double kb = yB * (xW * (yR * zG - yG * zR) + yW * (xG * zR - xR * zG) + zW * (xR * yG - xG * yR)) / denominator;
        return (kr, kb);
    }

    private static int Fixed(double value) => (int)Math.Round(value * 65536.0, MidpointRounding.AwayFromZero);
    private static int Fixed16(double value) => (int)Math.Round(value * 16384.0, MidpointRounding.AwayFromZero);

    /// <summary>
    /// R, G, B integers (each in [0, rgbMax]) of a <see cref="MatrixKind.YCgCo"/> or <see cref="MatrixKind.YCgCoR"/>
    /// sample: H.273 equations 54 to 57, or 62 to 65.
    /// </summary>
    private static void YCgCoToRgb(MatrixKind kind, int ySample, int cbSample, int crSample, int cOffset, int rgbMax,
        out int r, out int g, out int b)
    {
        int cg = cbSample - cOffset, co = crSample - cOffset;
        if (kind == MatrixKind.YCgCo)
        {
            int t = ySample - cg;
            g = Math.Clamp(ySample + cg, 0, rgbMax);
            b = Math.Clamp(t - co, 0, rgbMax);
            r = Math.Clamp(t + co, 0, rgbMax);
        }
        else
        {
            int t = ySample - (cg >> 1);
            g = Math.Clamp(t + cg, 0, rgbMax);
            b = Math.Clamp(t - (co >> 1), 0, rgbMax);
            r = Math.Clamp(b + co, 0, rgbMax);
        }
    }

    internal static ushort SampleAlphaTo16(ushort sample, int alphaBitDepth, bool alphaFullRange)
    {
        if (alphaFullRange)
        {
            int max = (1 << alphaBitDepth) - 1;
            return (ushort)Math.Clamp(((long)sample * 65535 + (max >> 1)) / max, 0, 65535);
        }
        int scale = 1 << (alphaBitDepth - 8);
        int a = (int)Math.Round((sample - 16 * scale) * 65535.0 / (219 * scale));
        return (ushort)Math.Clamp(a, 0, 65535);
    }

    internal static void PixelToRgba16(
        ushort ySample, ushort cbSample, ushort crSample, bool monochrome,
        in Coefficients16 k, ushort alpha, bool premultiplied,
        out ushort rOut, out ushort gOut, out ushort bOut, out ushort aOut)
    {
        int r, g, b;
        int luma = ySample - k.YOffset;
        if (monochrome)
        {
            r = g = b = (int)Math.Clamp(((long)k.Y * luma + 8192) >> 14, 0, 65535);
        }
        else if (k.Kind == MatrixKind.Identity)
        {
            int u = cbSample - k.COffset;
            int v = crSample - k.COffset;
            r = (int)Math.Clamp(((long)k.Y * v + 8192) >> 14, 0, 65535);
            g = (int)Math.Clamp(((long)k.Y * luma + 8192) >> 14, 0, 65535);
            b = (int)Math.Clamp(((long)k.Y * u + 8192) >> 14, 0, 65535);
        }
        else if (k.Kind != MatrixKind.YCbCr)
        {
            YCgCoToRgb(k.Kind, ySample, cbSample, crSample, k.COffset, k.RgbMax, out int ri, out int gi, out int bi);
            r = (int)Math.Clamp(((long)k.Y * (ri - k.YOffset) + 8192) >> 14, 0, 65535);
            g = (int)Math.Clamp(((long)k.Y * (gi - k.YOffset) + 8192) >> 14, 0, 65535);
            b = (int)Math.Clamp(((long)k.Y * (bi - k.YOffset) + 8192) >> 14, 0, 65535);
        }
        else
        {
            int u = cbSample - k.COffset;
            int v = crSample - k.COffset;
            long yy = (long)k.Y * luma + 8192;
            r = (int)Math.Clamp((yy + (long)k.CrR * v) >> 14, 0, 65535);
            g = (int)Math.Clamp((yy - (long)k.CbG * u - (long)k.CrG * v) >> 14, 0, 65535);
            b = (int)Math.Clamp((yy + (long)k.CbB * u) >> 14, 0, 65535);
        }

        if (premultiplied && alpha > 0 && alpha < 65535)
        {
            r = (int)Math.Min(65535, ((long)r * 65535 + (alpha >> 1)) / alpha);
            g = (int)Math.Min(65535, ((long)g * 65535 + (alpha >> 1)) / alpha);
            b = (int)Math.Min(65535, ((long)b * 65535 + (alpha >> 1)) / alpha);
        }

        rOut = (ushort)r;
        gOut = (ushort)g;
        bOut = (ushort)b;
        aOut = alpha;
    }

    internal static byte SampleAlphaTo8(ushort sample, int alphaBitDepth, bool alphaFullRange)
    {
        if (alphaFullRange)
        {
            if (alphaBitDepth == 8) return (byte)Math.Min(sample, (ushort)255);
            int max = (1 << alphaBitDepth) - 1;
            return (byte)Math.Clamp((sample * 255 + (max >> 1)) / max, 0, 255);
        }
        int scale = 1 << (alphaBitDepth - 8);
        int a = (int)Math.Round((sample - 16 * scale) * 255.0 / (219 * scale));
        return (byte)Math.Clamp(a, 0, 255);
    }

    internal static void PixelToRgba(
        ushort ySample, ushort cbSample, ushort crSample, bool monochrome,
        in Coefficients k, byte alpha, bool premultiplied,
        out byte rOut, out byte gOut, out byte bOut, out byte aOut)
    {
        int r, g, b;
        int luma = ySample - k.YOffset;
        if (monochrome)
        {
            r = g = b = Math.Clamp((k.Y * luma + 32768) >> 16, 0, 255);
        }
        else if (k.Kind == MatrixKind.Identity)
        {
            int u = cbSample - k.COffset;
            int v = crSample - k.COffset;
            r = Math.Clamp((k.Y * v + 32768) >> 16, 0, 255);
            g = Math.Clamp((k.Y * luma + 32768) >> 16, 0, 255);
            b = Math.Clamp((k.Y * u + 32768) >> 16, 0, 255);
        }
        else if (k.Kind != MatrixKind.YCbCr)
        {
            YCgCoToRgb(k.Kind, ySample, cbSample, crSample, k.COffset, k.RgbMax, out int ri, out int gi, out int bi);
            r = Math.Clamp((k.Y * (ri - k.YOffset) + 32768) >> 16, 0, 255);
            g = Math.Clamp((k.Y * (gi - k.YOffset) + 32768) >> 16, 0, 255);
            b = Math.Clamp((k.Y * (bi - k.YOffset) + 32768) >> 16, 0, 255);
        }
        else
        {
            int u = cbSample - k.COffset;
            int v = crSample - k.COffset;
            int yy = k.Y * luma + 32768;
            r = Math.Clamp((yy + k.CrR * v) >> 16, 0, 255);
            g = Math.Clamp((yy - k.CbG * u - k.CrG * v) >> 16, 0, 255);
            b = Math.Clamp((yy + k.CbB * u) >> 16, 0, 255);
        }

        if (premultiplied && alpha > 0 && alpha < 255)
        {
            r = Math.Min(255, (r * 255 + (alpha >> 1)) / alpha);
            g = Math.Min(255, (g * 255 + (alpha >> 1)) / alpha);
            b = Math.Min(255, (b * 255 + (alpha >> 1)) / alpha);
        }

        rOut = (byte)r;
        gOut = (byte)g;
        bOut = (byte)b;
        aOut = alpha;
    }

    /// <summary>
    /// One row of opaque RGBA8 (alpha 255, straight) from Y and nearest-neighbour Cb / Cr: what
    /// <see cref="PixelToRgba"/> gives pixel by pixel, for every pixel of <paramref name="y"/>. Only for
    /// <see cref="Coefficients.RowKernels"/>. <paramref name="cb"/> and <paramref name="cr"/> hold at least
    /// <c>(width + subX) &gt;&gt; subX</c> samples (ignored when <paramref name="monochrome"/>); <paramref name="dst"/>
    /// holds <c>width × 4</c> bytes.
    /// </summary>
    internal static void RowToRgba8<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients k, Span<byte> dst) where T : unmanaged
    {
        int done = Vector128.IsHardwareAccelerated ? RowToRgba8Vector(y, cb, cr, monochrome, subX, in k, dst) : 0;
        RowToRgba8Scalar(y, cb, cr, monochrome, subX, in k, dst, done);
    }

    /// <summary>The scalar twin of <see cref="RowToRgba8Vector"/>, from pixel <paramref name="start"/>.</summary>
    internal static void RowToRgba8Scalar<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients k, Span<byte> dst, int start) where T : unmanaged
    {
        for (int x = start; x < y.Length; x++)
        {
            ushort cbs = monochrome ? (ushort)0 : (ushort)Px.Get(cb[x >> subX]);
            ushort crs = monochrome ? (ushort)0 : (ushort)Px.Get(cr[x >> subX]);
            PixelToRgba((ushort)Px.Get(y[x]), cbs, crs, monochrome, in k, 255, false,
                out dst[x * 4], out dst[x * 4 + 1], out dst[x * 4 + 2], out dst[x * 4 + 3]);
        }
    }

    /// <summary>
    /// <see cref="RowToRgba8"/> eight pixels at a time; returns how many pixels it wrote (a multiple of 8). The int32
    /// lanes cannot overflow: AV1 samples have at most 12 bits, and every coefficient of <see cref="For"/> is below
    /// 2^18 (the largest, 8-bit studio-range Cb→B, is about 1.1 × 2^17), so each product stays below 2^30 and the
    /// three-term sums below 2^31, as in the scalar int arithmetic. A monochrome row runs the same formula with zero
    /// chroma coefficients, which is the scalar monochrome branch.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int RowToRgba8Vector<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients k, Span<byte> dst) where T : unmanaged
    {
        int width = y.Length;
        // Every index below is checked here once: y and dst cover width pixels, cb / cr the chroma samples read.
        int chromaLen = monochrome ? int.MaxValue : Math.Min(cb.Length, cr.Length);
        if (dst.Length < width * 4)
            return 0;
        ref T yRef = ref MemoryMarshal.GetReference(y);
        ref T cbRef = ref MemoryMarshal.GetReference(cb);
        ref T crRef = ref MemoryMarshal.GetReference(cr);
        ref byte dRef = ref MemoryMarshal.GetReference(dst);
        int crR = monochrome ? 0 : k.CrR, cbG = monochrome ? 0 : k.CbG, crG = monochrome ? 0 : k.CrG, cbB = monochrome ? 0 : k.CbB;

        int x = 0;
        if (Avx2.IsSupported)
        {
            var yOff = Vector256.Create(k.YOffset);
            var cOff = Vector256.Create(k.COffset);
            var kY = Vector256.Create(k.Y);
            var kCrR = Vector256.Create(crR);
            var kCbG = Vector256.Create(cbG);
            var kCrG = Vector256.Create(crG);
            var kCbB = Vector256.Create(cbB);
            var round = Vector256.Create(32768);
            var max = Vector256.Create(255);
            var opaque = Vector256.Create(unchecked((int)0xFF000000));
            for (; x + 16 <= width; x += 16)
            {
                // Chroma of pixels x .. x + 15: 16 samples, or 8 each repeated twice.
                int cx = x >> subX;
                if (!monochrome && cx + (16 >> subX) > chromaLen)
                    break; // the 128-bit loop and the scalar tail finish the row
                var y16 = Px.Load16U16V256(ref Unsafe.Add(ref yRef, (nint)x)).AsInt16();
                Vector256<short> cb16, cr16;
                if (monochrome)
                {
                    cb16 = cr16 = y16; // multiplied by zero coefficients
                }
                else if (subX == 0)
                {
                    cb16 = Px.Load16U16V256(ref Unsafe.Add(ref cbRef, (nint)cx)).AsInt16();
                    cr16 = Px.Load16U16V256(ref Unsafe.Add(ref crRef, (nint)cx)).AsInt16();
                }
                else
                {
                    var c8 = Px.Load8U16(ref Unsafe.Add(ref cbRef, (nint)cx));
                    cb16 = Vector256.Create(Sse2.UnpackLow(c8, c8), Sse2.UnpackHigh(c8, c8)).AsInt16();
                    c8 = Px.Load8U16(ref Unsafe.Add(ref crRef, (nint)cx));
                    cr16 = Vector256.Create(Sse2.UnpackLow(c8, c8), Sse2.UnpackHigh(c8, c8)).AsInt16();
                }
                for (int half = 0; half < 2; half++)
                {
                    // Samples are below 2^12: the 16-bit lanes zero-extend to the same int32 values.
                    var luma = Avx2.ConvertToVector256Int32((half == 0 ? y16.GetLower() : y16.GetUpper()).AsUInt16()) - yOff;
                    var u = Avx2.ConvertToVector256Int32((half == 0 ? cb16.GetLower() : cb16.GetUpper()).AsUInt16()) - cOff;
                    var v = Avx2.ConvertToVector256Int32((half == 0 ? cr16.GetLower() : cr16.GetUpper()).AsUInt16()) - cOff;
                    var yy = kY * luma + round;
                    var r = Vector256.Min(Vector256.Max(Vector256.ShiftRightArithmetic(yy + kCrR * v, 16), Vector256<int>.Zero), max);
                    var g = Vector256.Min(Vector256.Max(Vector256.ShiftRightArithmetic(yy - kCbG * u - kCrG * v, 16), Vector256<int>.Zero), max);
                    var b = Vector256.Min(Vector256.Max(Vector256.ShiftRightArithmetic(yy + kCbB * u, 16), Vector256<int>.Zero), max);
                    (r | Vector256.ShiftLeft(g, 8) | Vector256.ShiftLeft(b, 16) | opaque).AsByte()
                        .StoreUnsafe(ref dRef, (nuint)((x + half * 8) * 4));
                }
            }
        }

        {
            var yOff = Vector128.Create(k.YOffset);
            var cOff = Vector128.Create(k.COffset);
            var kY = Vector128.Create(k.Y);
            var kCrR = Vector128.Create(crR);
            var kCbG = Vector128.Create(cbG);
            var kCrG = Vector128.Create(crG);
            var kCbB = Vector128.Create(cbB);
            var round = Vector128.Create(32768);
            var max = Vector128.Create(255);
            var opaque = Vector128.Create(unchecked((int)0xFF000000));
            var dup = Vector128.Create((ushort)0, 0, 1, 1, 2, 2, 3, 3);
            for (; x + 8 <= width; x += 8)
            {
                int cx = x >> subX;
                if (!monochrome && cx + (8 >> subX) > chromaLen)
                    break; // the scalar tail finishes the row
                var yv = Px.Load8U16(ref Unsafe.Add(ref yRef, (nint)x));
                Vector128<ushort> cbv, crv;
                if (monochrome)
                {
                    cbv = crv = yv; // multiplied by zero coefficients
                }
                else if (subX == 0)
                {
                    cbv = Px.Load8U16(ref Unsafe.Add(ref cbRef, (nint)cx));
                    crv = Px.Load8U16(ref Unsafe.Add(ref crRef, (nint)cx));
                }
                else
                {
                    // Four chroma samples, each for two pixels (a full 8-sample load could read past the row).
                    cbv = Vector128.Shuffle(Load4U16(ref Unsafe.Add(ref cbRef, (nint)cx)), dup);
                    crv = Vector128.Shuffle(Load4U16(ref Unsafe.Add(ref crRef, (nint)cx)), dup);
                }
                for (int half = 0; half < 2; half++)
                {
                    var luma = (half == 0 ? Vector128.WidenLower(yv) : Vector128.WidenUpper(yv)).AsInt32() - yOff;
                    var u = (half == 0 ? Vector128.WidenLower(cbv) : Vector128.WidenUpper(cbv)).AsInt32() - cOff;
                    var v = (half == 0 ? Vector128.WidenLower(crv) : Vector128.WidenUpper(crv)).AsInt32() - cOff;
                    var yy = kY * luma + round;
                    var r = Vector128.Min(Vector128.Max(Vector128.ShiftRightArithmetic(yy + kCrR * v, 16), Vector128<int>.Zero), max);
                    var g = Vector128.Min(Vector128.Max(Vector128.ShiftRightArithmetic(yy - kCbG * u - kCrG * v, 16), Vector128<int>.Zero), max);
                    var b = Vector128.Min(Vector128.Max(Vector128.ShiftRightArithmetic(yy + kCbB * u, 16), Vector128<int>.Zero), max);
                    (r | Vector128.ShiftLeft(g, 8) | Vector128.ShiftLeft(b, 16) | opaque).AsByte()
                        .StoreUnsafe(ref dRef, (nuint)((x + half * 4) * 4));
                }
            }
        }
        return x;
    }

    /// <summary>Four samples into the low 16-bit lanes (the upper four lanes are not used).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Load4U16<T>(ref T p) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
            return Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.As<T, byte>(ref p))).AsByte());
        return Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<T, byte>(ref p))).AsUInt16();
    }

    /// <summary>
    /// One row of opaque RGBA16 (alpha 65535, straight): what <see cref="PixelToRgba16"/> gives pixel by pixel. The
    /// same contract as <see cref="RowToRgba8"/>, with <paramref name="dst"/> holding <c>width × 4</c> samples.
    /// </summary>
    internal static void RowToRgba16<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients16 k, Span<ushort> dst) where T : unmanaged
    {
        int done = Vector128.IsHardwareAccelerated ? RowToRgba16Vector(y, cb, cr, monochrome, subX, in k, dst) : 0;
        RowToRgba16Scalar(y, cb, cr, monochrome, subX, in k, dst, done);
    }

    /// <summary>The scalar twin of <see cref="RowToRgba16Vector"/>, from pixel <paramref name="start"/>.</summary>
    internal static void RowToRgba16Scalar<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients16 k, Span<ushort> dst, int start) where T : unmanaged
    {
        for (int x = start; x < y.Length; x++)
        {
            ushort cbs = monochrome ? (ushort)0 : (ushort)Px.Get(cb[x >> subX]);
            ushort crs = monochrome ? (ushort)0 : (ushort)Px.Get(cr[x >> subX]);
            PixelToRgba16((ushort)Px.Get(y[x]), cbs, crs, monochrome, in k, 65535, false,
                out dst[x * 4], out dst[x * 4 + 1], out dst[x * 4 + 2], out dst[x * 4 + 3]);
        }
    }

    /// <summary>
    /// <see cref="RowToRgba16"/> eight pixels at a time; returns how many pixels it wrote. The scalar sums
    /// (<c>Y·luma + 8192 + C·chroma</c>, 14 fraction bits) need 64 bits: a coefficient reaches about 2^21. Each
    /// coefficient is split as <c>hi·2^14 + lo</c> (all of them are positive), so the sum is
    /// <c>hiSum·2^14 + loSum</c> and <c>sum &gt;&gt; 14 = hiSum + (loSum &gt;&gt; 14)</c> exactly (an arithmetic
    /// shift is a floor). With samples of at most 12 bits each lo product is below 2^26 in magnitude, so loSum stays
    /// below 2^28; hi is below 2^9 (8-bit studio range has the largest, about 300), so hiSum stays below 2^22. Both fit int32.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int RowToRgba16Vector<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients16 k, Span<ushort> dst) where T : unmanaged
    {
        var yOff = Vector128.Create(k.YOffset);
        var cOff = Vector128.Create(k.COffset);
        var yHi = Vector128.Create(k.Y >> 14);
        var yLo = Vector128.Create(k.Y & 16383);
        int crR = monochrome ? 0 : k.CrR, cbG = monochrome ? 0 : k.CbG, crG = monochrome ? 0 : k.CrG, cbB = monochrome ? 0 : k.CbB;
        var crRHi = Vector128.Create(crR >> 14);
        var crRLo = Vector128.Create(crR & 16383);
        var cbGHi = Vector128.Create(cbG >> 14);
        var cbGLo = Vector128.Create(cbG & 16383);
        var crGHi = Vector128.Create(crG >> 14);
        var crGLo = Vector128.Create(crG & 16383);
        var cbBHi = Vector128.Create(cbB >> 14);
        var cbBLo = Vector128.Create(cbB & 16383);
        var round = Vector128.Create(8192);
        var max = Vector128.Create(65535);
        var opaque = Vector128.Create(unchecked((int)0xFFFF0000));
        var dup = Vector128.Create((ushort)0, 0, 1, 1, 2, 2, 3, 3);

        int width = y.Length;
        int x = 0;
        for (; x + 8 <= width; x += 8)
        {
            var yv = Load8(y, x);
            Vector128<ushort> cbv, crv;
            if (monochrome)
            {
                cbv = crv = yv; // multiplied by zero coefficients
            }
            else if (subX == 0)
            {
                cbv = Load8(cb, x);
                crv = Load8(cr, x);
            }
            else
            {
                int cx = x >> 1;
                if (cx + 8 > cb.Length || cx + 8 > cr.Length)
                    break; // the scalar tail finishes the row
                cbv = Vector128.Shuffle(Load8(cb, cx), dup);
                crv = Vector128.Shuffle(Load8(cr, cx), dup);
            }
            Pixels16(Vector128.WidenLower(yv), Vector128.WidenLower(cbv), Vector128.WidenLower(crv), dst.Slice(x * 4, 16));
            Pixels16(Vector128.WidenUpper(yv), Vector128.WidenUpper(cbv), Vector128.WidenUpper(crv), dst.Slice(x * 4 + 16, 16));
        }
        return x;

        void Pixels16(Vector128<uint> ys, Vector128<uint> cbs, Vector128<uint> crs, Span<ushort> d)
        {
            var luma = ys.AsInt32() - yOff;
            var u = cbs.AsInt32() - cOff;
            var v = crs.AsInt32() - cOff;
            var hiY = yHi * luma;
            var loY = yLo * luma + round;
            var r = Clamp(hiY + crRHi * v + Vector128.ShiftRightArithmetic(loY + crRLo * v, 14), max);
            var g = Clamp(hiY - cbGHi * u - crGHi * v + Vector128.ShiftRightArithmetic(loY - cbGLo * u - crGLo * v, 14), max);
            var b = Clamp(hiY + cbBHi * u + Vector128.ShiftRightArithmetic(loY + cbBLo * u, 14), max);
            var rg = (r | Vector128.ShiftLeft(g, 16)).AsUInt32();
            var ba = (b | opaque).AsUInt32();
            var p01 = Vector128.WidenLower(rg) | Vector128.ShiftLeft(Vector128.WidenLower(ba), 32);
            var p23 = Vector128.WidenUpper(rg) | Vector128.ShiftLeft(Vector128.WidenUpper(ba), 32);
            p01.AsUInt16().CopyTo(d);
            p23.AsUInt16().CopyTo(d[8..]);
        }
    }

    /// <summary>
    /// <see cref="RowToRgba16"/> followed by keeping each sample's high byte (what converting RGBA16 to RGBA8 does),
    /// in one pass: <c>clamp(s, 0, 65535) &gt;&gt; 8</c> of the same sums, written as opaque RGBA8.
    /// </summary>
    internal static void RowToRgba8Wide<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients16 k, Span<byte> dst) where T : unmanaged
    {
        int done = Vector128.IsHardwareAccelerated ? RowToRgba8WideVector(y, cb, cr, monochrome, subX, in k, dst) : 0;
        RowToRgba8WideScalar(y, cb, cr, monochrome, subX, in k, dst, done);
    }

    /// <summary>The scalar twin of <see cref="RowToRgba8WideVector"/>, from pixel <paramref name="start"/>.</summary>
    internal static void RowToRgba8WideScalar<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients16 k, Span<byte> dst, int start) where T : unmanaged
    {
        for (int x = start; x < y.Length; x++)
        {
            ushort cbs = monochrome ? (ushort)0 : (ushort)Px.Get(cb[x >> subX]);
            ushort crs = monochrome ? (ushort)0 : (ushort)Px.Get(cr[x >> subX]);
            PixelToRgba16((ushort)Px.Get(y[x]), cbs, crs, monochrome, in k, 65535, false, out ushort r, out ushort g, out ushort b, out _);
            dst[x * 4] = (byte)(r >> 8);
            dst[x * 4 + 1] = (byte)(g >> 8);
            dst[x * 4 + 2] = (byte)(b >> 8);
            dst[x * 4 + 3] = 255;
        }
    }

    /// <summary><see cref="RowToRgba8Wide"/> eight pixels at a time, with the sums of <see cref="RowToRgba16Vector"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int RowToRgba8WideVector<T>(ReadOnlySpan<T> y, ReadOnlySpan<T> cb, ReadOnlySpan<T> cr,
        bool monochrome, int subX, in Coefficients16 k, Span<byte> dst) where T : unmanaged
    {
        var yOff = Vector128.Create(k.YOffset);
        var cOff = Vector128.Create(k.COffset);
        var yHi = Vector128.Create(k.Y >> 14);
        var yLo = Vector128.Create(k.Y & 16383);
        int crR = monochrome ? 0 : k.CrR, cbG = monochrome ? 0 : k.CbG, crG = monochrome ? 0 : k.CrG, cbB = monochrome ? 0 : k.CbB;
        var crRHi = Vector128.Create(crR >> 14);
        var crRLo = Vector128.Create(crR & 16383);
        var cbGHi = Vector128.Create(cbG >> 14);
        var cbGLo = Vector128.Create(cbG & 16383);
        var crGHi = Vector128.Create(crG >> 14);
        var crGLo = Vector128.Create(crG & 16383);
        var cbBHi = Vector128.Create(cbB >> 14);
        var cbBLo = Vector128.Create(cbB & 16383);
        var round = Vector128.Create(8192);
        var max = Vector128.Create(65535);
        var opaque = Vector128.Create(unchecked((int)0xFF000000));
        var dup = Vector128.Create((ushort)0, 0, 1, 1, 2, 2, 3, 3);

        int width = y.Length;
        int x = 0;
        for (; x + 8 <= width; x += 8)
        {
            var yv = Load8(y, x);
            Vector128<ushort> cbv, crv;
            if (monochrome)
            {
                cbv = crv = yv; // multiplied by zero coefficients
            }
            else if (subX == 0)
            {
                cbv = Load8(cb, x);
                crv = Load8(cr, x);
            }
            else
            {
                int cx = x >> 1;
                if (cx + 8 > cb.Length || cx + 8 > cr.Length)
                    break; // the scalar tail finishes the row
                cbv = Vector128.Shuffle(Load8(cb, cx), dup);
                crv = Vector128.Shuffle(Load8(cr, cx), dup);
            }
            Pixels8(Vector128.WidenLower(yv), Vector128.WidenLower(cbv), Vector128.WidenLower(crv), dst.Slice(x * 4, 16));
            Pixels8(Vector128.WidenUpper(yv), Vector128.WidenUpper(cbv), Vector128.WidenUpper(crv), dst.Slice(x * 4 + 16, 16));
        }
        return x;

        void Pixels8(Vector128<uint> ys, Vector128<uint> cbs, Vector128<uint> crs, Span<byte> d)
        {
            var luma = ys.AsInt32() - yOff;
            var u = cbs.AsInt32() - cOff;
            var v = crs.AsInt32() - cOff;
            var hiY = yHi * luma;
            var loY = yLo * luma + round;
            var r = Clamp(hiY + crRHi * v + Vector128.ShiftRightArithmetic(loY + crRLo * v, 14), max);
            var g = Clamp(hiY - cbGHi * u - crGHi * v + Vector128.ShiftRightArithmetic(loY - cbGLo * u - crGLo * v, 14), max);
            var b = Clamp(hiY + cbBHi * u + Vector128.ShiftRightArithmetic(loY + cbBLo * u, 14), max);
            // r, g, b are in [0, 65535]: their high bytes land in bytes 0, 1, 2 of each pixel.
            var px = Vector128.ShiftRightLogical(r, 8) | (g & Vector128.Create(0xFF00)) | Vector128.ShiftLeft(Vector128.ShiftRightLogical(b, 8), 16) | opaque;
            px.AsByte().CopyTo(d);
        }
    }

    /// <summary>
    /// Eight samples of <paramref name="s"/> from <paramref name="at"/> in 16-bit lanes (a byte row is widened). The
    /// slice checks that all eight are in the row before the unchecked load reads them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Load8<T>(ReadOnlySpan<T> s, int at) where T : unmanaged =>
        Px.Load8U16(ref MemoryMarshal.GetReference(s.Slice(at, 8)));

    /// <summary>
    /// Copies a row of samples into 16-bit samples: a ushort row as it is, a byte row widened (the public plane
    /// outputs are ushort whatever the decoded storage). <paramref name="dst"/> holds at least
    /// <c><paramref name="src"/>.Length</c> samples.
    /// </summary>
    internal static void WidenRow<T>(ReadOnlySpan<T> src, Span<ushort> dst) where T : unmanaged
    {
        if (!Px.Is8<T>())
        {
            MemoryMarshal.Cast<T, ushort>(src).CopyTo(dst);
            return;
        }
        ReadOnlySpan<byte> b = MemoryMarshal.Cast<T, byte>(src);
        int done = Vector128.IsHardwareAccelerated ? WidenBytesVector(b, dst) : 0;
        WidenBytesScalar(b, dst, done);
    }

    /// <summary>The scalar twin of <see cref="WidenBytesVector"/>, from sample <paramref name="start"/>.</summary>
    internal static void WidenBytesScalar(ReadOnlySpan<byte> src, Span<ushort> dst, int start)
    {
        dst = dst[..src.Length];
        for (int x = start; x < src.Length; x++)
            dst[x] = src[x];
    }

    /// <summary><see cref="WidenRow{T}"/> of a byte row sixteen samples at a time; returns how many it wrote.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int WidenBytesVector(ReadOnlySpan<byte> src, Span<ushort> dst)
    {
        dst = dst[..src.Length];
        int x = 0;
        for (; x + 16 <= src.Length; x += 16)
        {
            var (lo, hi) = Vector128.Widen(Vector128.Create(src.Slice(x, 16)));
            lo.CopyTo(dst.Slice(x, 8));
            hi.CopyTo(dst.Slice(x + 8, 8));
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Clamp(Vector128<int> value, Vector128<int> max) =>
        Vector128.Min(Vector128.Max(value, Vector128<int>.Zero), max);
}
