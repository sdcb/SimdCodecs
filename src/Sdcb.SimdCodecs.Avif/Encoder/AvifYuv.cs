using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif.Av1;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>
/// Pixels to the planes the encoder codes: full-range YCbCr (ITU-T H.273) with chroma averaged over the samples it
/// covers (centred siting), GBR for a lossless picture, or grey; and the alpha plane. Samples are scaled from 8 or 16
/// bits to the coded depth and rounded to nearest.
/// </summary>
internal static class AvifYuv
{
    /// <summary>KR and KB of the matrices the encoder writes.</summary>
    private static (float Kr, float Kb) Weights(int matrix) => matrix == 9 ? (0.2627f, 0.0593f) : (0.299f, 0.114f);

    /// <summary>
    /// Fills <paramref name="color"/> (and <paramref name="alpha"/>, when given) from <paramref name="pixels"/>. The colour
    /// planes hold premultiplied colour when <paramref name="premultiply"/>; straight colour otherwise.
    /// </summary>
    internal static void Fill(ReadOnlySpan<byte> pixels, int stride, PixelFormat format, Av1Picture color, Av1Picture? alpha, bool premultiply)
    {
        int w = color.Width, h = color.Height;
        bool wide = format.BytesPerSample == 2;
        var native = wide
            ? premultiply ? PixelFormat.Rgba64Premultiplied : PixelFormat.Rgba64
            : premultiply ? PixelFormat.Rgba32Premultiplied : PixelFormat.Rgba32;
        if (color.Monochrome && !format.HasAlpha)
            native = wide ? PixelFormat.Gray16 : PixelFormat.Gray8;
        int step = native.Channels;
        byte[] row = new byte[w * native.BytesPerPixel];
        int padded = (w + 15) & ~15;
        float[] r = new float[padded], g = new float[padded], b = new float[padded], a = new float[padded];
        float[] y = new float[padded], cb = new float[padded], cr = new float[padded];
        float[] cb2 = new float[padded], cr2 = new float[padded];
        float max = (1 << color.BitDepth) - 1, scale = max / (wide ? 65535f : 255f);
        bool identity = color.MatrixCoefficients == 0 && !color.Monochrome;
        int subX = color.SubsamplingX, subY = color.SubsamplingY;
        int bpp = format.BytesPerPixel;

        for (int i = 0; i < h; i++)
        {
            var source = pixels.Slice(i * stride, w * bpp);
            if (format == native) source.CopyTo(row);
            else PixelConverter.ConvertRow(source, format, row, native, w);

            if (step == 1)
            {
                Split(row, wide, 1, 0, w, scale, y);
                Store(color, 0, i, w, y);
                continue;
            }
            Split(row, wide, 4, 0, w, scale, r);
            Split(row, wide, 4, 1, w, scale, g);
            Split(row, wide, 4, 2, w, scale, b);
            if (alpha is not null)
            {
                Split(row, wide, 4, 3, w, scale, a);
                Store(alpha, 0, i, w, a);
            }
            if (color.Monochrome)
            {
                Store(color, 0, i, w, r); // grey: every channel alike
                continue;
            }
            if (identity)
            {
                Store(color, 0, i, w, g);
                Store(color, 1, i, w, b);
                Store(color, 2, i, w, r);
                continue;
            }

            var (kr, kb) = Weights(color.MatrixCoefficients);
            Matrix(r, g, b, y, cb, cr, padded, kr, kb, (int)max / 2 + 1);
            Store(color, 0, i, w, y);
            if (subX != 0)
            {
                Halve(cb, w);
                Halve(cr, w);
            }
            int cw = (w + subX) >> subX;
            if (subY == 0)
            {
                Store(color, 1, i, cw, cb);
                Store(color, 2, i, cw, cr);
            }
            else if ((i & 1) == 0 && i + 1 < h)
            {
                (cb, cb2) = (cb2, cb);
                (cr, cr2) = (cr2, cr);
            }
            else
            {
                if ((i & 1) != 0)
                {
                    Average(cb, cb2, cw);
                    Average(cr, cr2, cw);
                }
                Store(color, 1, i >> 1, cw, cb);
                Store(color, 2, i >> 1, cw, cr);
            }
        }
        Av1FrameEncoder.ExtendEdges(color);
        if (alpha is not null)
            Av1FrameEncoder.ExtendEdges(alpha);
    }

    /// <summary>One channel of an interleaved row, scaled.</summary>
    private static void Split(byte[] row, bool wide, int step, int channel, int w, float scale, float[] dst)
    {
        if (wide)
        {
            var s = MemoryMarshal.Cast<byte, ushort>(row);
            for (int i = 0; i < w; i++) dst[i] = s[i * step + channel] * scale;
        }
        else
        {
            for (int i = 0; i < w; i++) dst[i] = row[i * step + channel] * scale;
        }
        for (int i = w; i < dst.Length; i++) dst[i] = dst[w - 1];
    }

    private static void Matrix(float[] r, float[] g, float[] b, float[] y, float[] cb, float[] cr, int n, float kr, float kb, float half)
    {
        float kg = 1 - kr - kb, u = 0.5f / (1 - kb), v = 0.5f / (1 - kr);
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            // n is a multiple of 16; the spans check the range.
            for (; i < n; i += 4)
            {
                var vr = Vector128.Create(r.AsSpan(i, 4));
                var vg = Vector128.Create(g.AsSpan(i, 4));
                var vb = Vector128.Create(b.AsSpan(i, 4));
                var vy = vr * Vector128.Create(kr) + vg * Vector128.Create(kg) + vb * Vector128.Create(kb);
                vy.CopyTo(y.AsSpan(i, 4));
                ((vb - vy) * Vector128.Create(u) + Vector128.Create(half)).CopyTo(cb.AsSpan(i, 4));
                ((vr - vy) * Vector128.Create(v) + Vector128.Create(half)).CopyTo(cr.AsSpan(i, 4));
            }
        }
        for (; i < n; i++)
        {
            float l = r[i] * kr + g[i] * kg + b[i] * kb;
            y[i] = l;
            cb[i] = (b[i] - l) * u + half;
            cr[i] = (r[i] - l) * v + half;
        }
    }

    /// <summary>Averages pairs in place; an odd last sample stands alone (its neighbour repeats it).</summary>
    private static void Halve(float[] s, int w)
    {
        for (int i = 0; i < (w + 1) >> 1; i++)
            s[i] = (s[2 * i] + (2 * i + 1 < w ? s[2 * i + 1] : s[2 * i])) * 0.5f;
    }

    private static void Average(float[] s, float[] t, int n)
    {
        for (int i = 0; i < n; i++) s[i] = (s[i] + t[i]) * 0.5f;
    }

    private static void Store(Av1Picture picture, int plane, int row, int n, float[] src)
    {
        int at = row * picture.PlaneStrides[plane], max = (1 << picture.BitDepth) - 1;
        if (picture.BytePlanes) Round(src.AsSpan(0, n), picture.PlanesOf<byte>()[plane].AsSpan(at, n), max);
        else Round(src.AsSpan(0, n), picture.PlanesOf<ushort>()[plane].AsSpan(at, n), max);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Round<T>(ReadOnlySpan<float> src, Span<T> dst, int max) where T : unmanaged
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            // Range: i + 4 <= the common length of both spans.
            for (; i <= src.Length - 4; i += 4)
            {
                var v = Vector128.ConvertToInt32Native(Vector128.Create(src.Slice(i, 4)) + Vector128.Create(0.5f));
                Px.Store4(ref dst[i], Vector128.Min(Vector128.Max(v, Vector128<int>.Zero), Vector128.Create(max)));
            }
        }
        for (; i < src.Length; i++)
            dst[i] = Px.Make<T>(Math.Clamp((int)(src[i] + 0.5f), 0, max));
    }

    /// <summary>Whether every pixel's alpha is at its maximum, in any format that has one.</summary>
    internal static bool IsOpaque(ReadOnlySpan<byte> pixels, int width, int height, int stride, PixelFormat format)
    {
        int bpp = format.BytesPerPixel, size = format.BytesPerSample;
        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * stride, width * bpp);
            for (int x = bpp - size; x < row.Length; x += bpp)
            {
                if (row[x] != 0xFF || (size == 2 && row[x + 1] != 0xFF)) return false;
            }
        }
        return true;
    }
}
