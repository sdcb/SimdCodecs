using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AvifFixtures;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif.Av1;
using static AvifFixtures.NativeAvifFull;

namespace Sdcb.SimdCodecs.Avif.Benchmarks;

/// <summary>
/// Encoder comparison with libavif + libaom (a black box through its public API): both are given the same YCbCr planes,
/// both files are decoded by our decoder (byte-exact with dav1d), and the planes are scored against the source. Curves over
/// a quality sweep are compared by the Bjøntegaard delta rate: the mean size difference at equal quality. Time is CPU time
/// of single-threaded encodes, which another load on the machine disturbs less than wall-clock time.
/// </summary>
internal static class EncodeBench
{
    internal sealed record Image(string Name, int Width, int Height, int BitDepth, AvifSubsampling Subsampling, ushort[][] Planes, byte[] Rgb);

    private sealed record Point(long Bytes, double Psnr, double Ssim);

    private sealed record Contestant(string Name, int[] Qualities, Func<Image, int, byte[]> Encode);

    internal sealed record Request(string? Images, double Megapixels, int[] Efforts, int[] Speeds, AvifSubsampling Subsampling, int BitDepth, double LambdaScale, bool Webp, string[] Tunings);

    private static string MastersDirectory =>
        Environment.GetEnvironmentVariable("AVIF_ENCODE_CORPUS")
        ?? Path.Combine(Root(), "benchmarks", "Sdcb.SimdCodecs.Jpeg.Benchmarks", ".cache", "corpus", "masters");

    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "SimdCodecs.slnx"))) return d.FullName;
        }
        return Directory.GetCurrentDirectory();
    }

    /// <summary>The corpus masters (`Sdcb.SimdCodecs.Jpeg.Benchmarks -- corpus` makes them), scaled down to about <paramref name="megapixels"/>, and a drawn screen.</summary>
    internal static List<Image> Load(string? pattern, double megapixels, AvifSubsampling subsampling, int bitDepth)
    {
        var images = new List<Image>();
        foreach (string file in Directory.GetFiles(MastersDirectory, "*.png").Order())
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (pattern is not null && !Regex.IsMatch(name, pattern)) continue;
            byte[] data = File.ReadAllBytes(file);
            ImageCodecs.TryReadInfo(data, out var info);
            int scale = 1;
            while ((double)info.Width * info.Height / (scale * scale) > megapixels * 1.6e6) scale *= 2;
            var options = new DecodeOptions { ScaleDenominator = scale };
            using var decoded = ImageCodecs.Decode(data, options);
            var rgb = new byte[decoded.Width * decoded.Height * 3];
            PixelConverter.TryConvert(decoded, rgb, 0, PixelFormat.Rgb24);
            images.Add(Planes(name, rgb, decoded.Width, decoded.Height, subsampling, bitDepth));
        }
        if (pattern is null || Regex.IsMatch("screen", pattern))
            images.Add(Screen(subsampling, bitDepth));
        return images;
    }

    /// <summary>A drawn page: flat panels, soft-edged glyph-like marks, and a shaded chart, so that no encoder reproduces it exactly at the qualities swept.</summary>
    private static Image Screen(AvifSubsampling subsampling, int bitDepth)
    {
        const int w = 960, h = 640;
        var rgb = new byte[w * h * 3];
        var random = new Random(7);
        void Fill(int x, int y, int fw, int fh, int color)
        {
            for (int j = Math.Max(0, y); j < Math.Min(h, y + fh); j++)
            {
                for (int i = Math.Max(0, x); i < Math.Min(w, x + fw); i++)
                    (rgb[(j * w + i) * 3], rgb[(j * w + i) * 3 + 1], rgb[(j * w + i) * 3 + 2]) = ((byte)(color >> 16), (byte)(color >> 8), (byte)color);
            }
        }
        Fill(0, 0, w, h, 0xF7F7F9);
        Fill(0, 0, w, 40, 0x24292F);
        Fill(0, 40, 220, h, 0xEAEEF2);
        for (int line = 0; line < 34; line++)
        {
            int color = ((int[])[0x24292F, 0xCF222E, 0x0550AE, 0x116329])[random.Next(4)];
            for (int x = 236; x < 236 + random.Next(100, 700); x += 7)
            {
                for (int k = 0; k < 5; k++)
                    Fill(x + random.Next(5), 56 + line * 17 + random.Next(9), random.Next(1, 5), random.Next(1, 3), color);
            }
        }
        for (int item = 0; item < 14; item++)
            Fill(16, 60 + item * 40, 60 + random.Next(120), 9, 0x57606A);
        for (int y = 380; y < 620; y++)
        {
            for (int x = 560; x < 940; x++)
            {
                double v = 0.5 + 0.4 * Math.Sin((x - 560) * 0.02) * Math.Cos((y - 380) * 0.03);
                int at = (y * w + x) * 3;
                (rgb[at], rgb[at + 1], rgb[at + 2]) = ((byte)(60 + 150 * v), (byte)(90 + 100 * v), (byte)(230 - 120 * v));
            }
        }
        // Soften the marks' edges, as antialiased text has.
        var soft = (byte[])rgb.Clone();
        for (int i = w * 3 + 3; i < rgb.Length - w * 3 - 3; i++)
            soft[i] = (byte)((rgb[i] * 4 + rgb[i - 3] + rgb[i + 3] + rgb[i - w * 3] + rgb[i + w * 3] + 4) >> 3);
        rgb = soft;
        return Planes("screen", rgb, w, h, subsampling, bitDepth);
    }

    private static Image Planes(string name, byte[] rgb, int w, int h, AvifSubsampling subsampling, int bitDepth)
    {
        var config = new Av1SequenceConfig
        {
            Width = w, Height = h, BitDepth = bitDepth, MatrixCoefficients = 6, SubX = subsampling == AvifSubsampling.Yuv444 ? 0 : 1,
            SubY = subsampling == AvifSubsampling.Yuv420 ? 1 : 0,
        };
        using var picture = new Av1FrameEncoder(config, new()).NewSource();
        AvifYuv.Fill(rgb, w * 3, PixelFormat.Rgb24, picture, null, premultiply: false);
        return new(name, w, h, bitDepth, subsampling, Copy(picture), rgb);
    }

    private static ushort[][] Copy(Av1Picture picture) => [.. Enumerable.Range(0, picture.PlaneCount).Select(p =>
    {
        int w = picture.OutputPlaneWidth(p), h = picture.OutputPlaneHeight(p), stride = picture.PlaneStrides[p];
        var plane = new ushort[w * h];
        for (int i = 0; i < plane.Length; i++)
            plane[i] = picture.BytePlanes ? picture.PlanesOf<byte>()[p][i / w * stride + i % w] : picture.PlanesOf<ushort>()[p][i / w * stride + i % w];
        return plane;
    })];

    internal static byte[] Ours(Image image, AvifEncodeOptions options) =>
        AvifEncoder.EncodePlanes(image.Planes[0], image.Planes[1], image.Planes[2], image.Width, image.Height, image.BitDepth,
            MatrixCoefficients.SMPTE170M, options with { Subsampling = image.Subsampling });

    /// <summary>libavif + libaom on the same planes, one thread. Quality 100 with the identity-free matrix is lossless.</summary>
    internal static unsafe byte[] Libaom(Image image, int quality, int speed, string? tune)
    {
        int format = image.Subsampling switch { AvifSubsampling.Yuv444 => AVIF_PIXEL_FORMAT_YUV444, AvifSubsampling.Yuv422 => AVIF_PIXEL_FORMAT_YUV422, _ => AVIF_PIXEL_FORMAT_YUV420 };
        var img = avifImageCreate((uint)image.Width, (uint)image.Height, (uint)image.BitDepth, format);
        var encoder = avifEncoderCreate();
        AvifRWData output = default;
        try
        {
            img->YuvRange = AVIF_RANGE_FULL;
            img->ColorPrimaries = 1;
            img->TransferCharacteristics = 13;
            img->MatrixCoefficients = 6;
            Check(avifImageAllocatePlanes(img, AVIF_PLANES_YUV));
            for (int p = 0; p < 3; p++)
            {
                byte* plane = avifImagePlane(img, p);
                uint stride = avifImagePlaneRowBytes(img, p), w = avifImagePlaneWidth(img, p);
                for (int i = 0; i < image.Planes[p].Length; i++)
                {
                    byte* row = plane + i / w * stride;
                    if (image.BitDepth > 8) ((ushort*)row)[i % w] = image.Planes[p][i];
                    else row[i % w] = (byte)image.Planes[p][i];
                }
            }
            encoder->CodecChoice = AVIF_CODEC_CHOICE_AOM;
            encoder->MaxThreads = 1;
            encoder->Speed = speed;
            encoder->Quality = quality;
            if (tune is not null)
                Check(avifEncoderSetCodecSpecificOption(encoder, "tune", tune));
            Check(avifEncoderWrite(encoder, img, &output));
            return new ReadOnlySpan<byte>(output.Data, (int)output.Size).ToArray();
        }
        finally
        {
            avifRWDataFree(&output);
            avifEncoderDestroy(encoder);
            avifImageDestroy(img);
        }

        static void Check(int rc)
        {
            if (rc != AVIF_RESULT_OK) throw new InvalidOperationException($"libavif: {Marshal.PtrToStringUTF8((nint)avifResultToString(rc))}");
        }
    }

    private static ushort[] DecodedLuma(byte[] file, Image image)
    {
        if (!file.AsSpan(4, 4).SequenceEqual("ftyp"u8))
        {
            // WebP: score the luma of its RGB.
            using var decoded = ImageCodecs.Decode(file);
            var rgb = new byte[image.Width * image.Height * 3];
            PixelConverter.TryConvert(decoded, rgb, 0, PixelFormat.Rgb24);
            return Planes("", rgb, image.Width, image.Height, AvifSubsampling.Yuv444, 8).Planes[0];
        }
        var y = new ushort[image.Planes[0].Length];
        if (!AvifImageDecoder.TryDecodePlanes(file, y, new ushort[image.Planes[1].Length], new ushort[image.Planes[2].Length]))
            throw new InvalidOperationException("The file does not decode.");
        return y;
    }

    private static Point Score(Image image, byte[] file)
    {
        ushort[] a = image.Planes[0], b = DecodedLuma(file, image);
        double sum = 0, max = (1 << image.BitDepth) - 1;
        for (int i = 0; i < a.Length; i++) sum += (double)(a[i] - b[i]) * (a[i] - b[i]);
        double psnr = 10 * Math.Log10(max * max / Math.Max(1e-9, sum / a.Length));
        return new(file.Length, psnr, -10 * Math.Log10(Math.Max(1e-10, 1 - Ssim(a, b, image.Width, image.Height, max))));
    }

    /// <summary>Mean SSIM over 8x8 windows every 4 samples.</summary>
    private static double Ssim(ushort[] a, ushort[] b, int w, int h, double max)
    {
        double c1 = Math.Pow(0.01 * max, 2), c2 = Math.Pow(0.03 * max, 2), total = 0;
        int n = 0;
        for (int y = 0; y + 8 <= h; y += 4)
        {
            for (int x = 0; x + 8 <= w; x += 4)
            {
                long sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
                for (int j = 0; j < 8; j++)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        long p = a[(y + j) * w + x + i], q = b[(y + j) * w + x + i];
                        sa += p; sb += q; saa += p * p; sbb += q * q; sab += p * q;
                    }
                }
                double ma = sa / 64.0, mb = sb / 64.0, va = saa / 64.0 - ma * ma, vb = sbb / 64.0 - mb * mb, cov = sab / 64.0 - ma * mb;
                total += (2 * ma * mb + c1) * (2 * cov + c2) / ((ma * ma + mb * mb + c1) * (va + vb + c2));
                n++;
            }
        }
        return total / n;
    }

    /// <summary>BD-rate (VCEG-M33): the mean log-rate gap over the common quality range, by piecewise-linear interpolation of dense sweeps.</summary>
    private static double BdRate(IEnumerable<Point> reference, IEnumerable<Point> test, Func<Point, double> quality)
    {
        (double Q, double R)[] Curve(IEnumerable<Point> points) => [.. points.Select(p => (quality(p), Math.Log(p.Bytes))).OrderBy(p => p.Item1)];
        var a = Curve(reference);
        var b = Curve(test);
        double lo = Math.Max(a[0].Q, b[0].Q), hi = Math.Min(a[^1].Q, b[^1].Q);
        if (hi <= lo) return double.NaN;
        double At((double Q, double R)[] c, double q)
        {
            int i = 1;
            while (i < c.Length - 1 && c[i].Q < q) i++;
            double t = (q - c[i - 1].Q) / (c[i].Q - c[i - 1].Q);
            return c[i - 1].R + t * (c[i].R - c[i - 1].R);
        }
        const int steps = 200;
        double sum = 0;
        for (int i = 0; i <= steps; i++)
        {
            double q = lo + (hi - lo) * i / steps;
            sum += At(b, q) - At(a, q);
        }
        return Math.Exp(sum / (steps + 1)) - 1;
    }

    internal static string Run(Request request)
    {
        var images = Load(request.Images, request.Megapixels, request.Subsampling, request.BitDepth);
        int[] sweep = [35, 50, 60, 70, 80, 90];
        var contestants = new List<Contestant>();
        foreach (int speed in request.Speeds)
            contestants.Add(new($"aom s{speed} tune=psnr", sweep, (i, q) => Libaom(i, q, speed, "psnr")));
        contestants.Add(new($"aom s{request.Speeds[0]} default", sweep, (i, q) => Libaom(i, q, request.Speeds[0], null)));
        if (request.Webp)
            contestants.Add(new("our WebP effort 4", [20, 40, 60, 75, 85, 93], (i, q) => ImageCodecs.Encode(i.Rgb, i.Width, i.Height, PixelFormat.Rgb24, ImageFormat.Webp, options: new Webp.WebpLossyEncodeOptions { Quality = q })));
        foreach (int effort in request.Efforts)
            contestants.Add(new($"ours effort {effort}", [30, 48, 62, 74, 84, 93], (i, q) => Ours(i, new() { Quality = q, Effort = effort, MaxDegreeOfParallelism = 1, LambdaScale = request.LambdaScale })));

        foreach (string tuning in request.Tunings)
        {
            // "4:KeepBelow=2,SplitAbove=80": an effort's search with some of its properties replaced.
            string[] parts = tuning.Split(':');
            int effort = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var search = Av1Search.ForEffort(effort);
            foreach (string assignment in parts[1].Split(','))
            {
                string[] pair = assignment.Split('=');
                var property = typeof(Av1Search).GetProperty(pair[0], System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                property.SetValue(search, Convert.ChangeType(pair[1], property.PropertyType, CultureInfo.InvariantCulture));
            }
            contestants.Add(new($"ours {tuning}", [30, 48, 62, 74, 84, 93], (i, q) => Ours(i, new() { Quality = q, Effort = effort, MaxDegreeOfParallelism = 1, LambdaScale = request.LambdaScale, Search = search })));
        }

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{images.Count} images of about {request.Megapixels} MP, {request.Subsampling} {request.BitDepth}-bit; BD-rate against {contestants[0].Name}, CPU time at one thread.");
        sb.AppendLine();
        sb.AppendLine("| Encoder | BD-rate PSNR-Y | BD-rate SSIM-Y | CPU ms / MP | " + string.Join(" | ", images.Select(i => i.Name)) + " |");
        sb.AppendLine("|---|---:|---:|---:|" + string.Concat(images.Select(_ => "---:|")));
        var curves = new List<Point>[contestants.Count, images.Count];
        double megapixels = images.Sum(i => i.Width * (double)i.Height) / 1e6;
        for (int c = 0; c < contestants.Count; c++)
        {
            double cpu = 0;
            var contestant = contestants[c];
            if (contestant.Name.StartsWith("ours", StringComparison.Ordinal))
                contestant.Encode(images[0], contestant.Qualities[0]); // past the first tier
            for (int i = 0; i < images.Count; i++)
            {
                curves[c, i] = [];
                foreach (int q in contestant.Qualities)
                {
                    var before = Process.GetCurrentProcess().TotalProcessorTime;
                    byte[] file = contestant.Encode(images[i], q);
                    cpu += (Process.GetCurrentProcess().TotalProcessorTime - before).TotalMilliseconds;
                    curves[c, i].Add(Score(images[i], file));
                }
            }
            double[] psnr = [.. Enumerable.Range(0, images.Count).Select(i => BdRate(curves[0, i], curves[c, i], p => p.Psnr))];
            double[] ssim = [.. Enumerable.Range(0, images.Count).Select(i => BdRate(curves[0, i], curves[c, i], p => p.Ssim))];
            // The drawn screen is reported in its own column and left out of the photographs' mean.
            double Mean(double[] rates) => rates.Where((_, i) => images.Count == 1 || images[i].Name != "screen").Average();
            string row = string.Create(CultureInfo.InvariantCulture, $"| {contestant.Name} | {Mean(psnr):+0.0%;-0.0%} | {Mean(ssim):+0.0%;-0.0%} | {cpu / contestant.Qualities.Length / megapixels:0} | {string.Join(" | ", psnr.Select(p => p.ToString("+0.0%;-0.0%", CultureInfo.InvariantCulture)))} |");
            sb.AppendLine(row);
            Console.Error.WriteLine(row);
        }
        return sb.ToString();
    }

    /// <summary>Lossless size and CPU time on the same planes (libaom at quality 100 is lossless).</summary>
    internal static string RunLossless(Request request)
    {
        var images = Load(request.Images, request.Megapixels, request.Subsampling, request.BitDepth);
        var sb = new StringBuilder();
        sb.AppendLine("| Image | " + string.Join(" | ", request.Speeds.Select(s => $"aom s{s}")) + " | " + string.Join(" | ", request.Efforts.Select(e => $"ours effort {e}")) + " |");
        sb.AppendLine("|---|" + string.Concat(Enumerable.Repeat("---:|", request.Speeds.Length + request.Efforts.Length)));
        foreach (var image in images)
        {
            var cells = new List<string>();
            long reference = 0;
            foreach (var encode in request.Speeds.Select(s => (Func<byte[]>)(() => Libaom(image, 100, s, "psnr")))
                         .Concat(request.Efforts.Select(e => (Func<byte[]>)(() => Ours(image, new() { Lossless = true, Effort = e, MaxDegreeOfParallelism = 1 })))))
            {
                var before = Process.GetCurrentProcess().TotalProcessorTime;
                byte[] file = encode();
                double cpu = (Process.GetCurrentProcess().TotalProcessorTime - before).TotalMilliseconds;
                if (!DecodedLuma(file, image).AsSpan().SequenceEqual(image.Planes[0])) throw new InvalidOperationException($"Encoder {cells.Count} of {image.Name} is not lossless.");
                if (reference == 0) reference = file.Length;
                cells.Add(string.Create(CultureInfo.InvariantCulture, $"{file.Length / 1024.0:0} KB {(double)file.Length / reference - 1:+0.0%;-0.0%} {cpu:0} ms"));
            }
            sb.AppendLine($"| {image.Name} | {string.Join(" | ", cells)} |");
        }
        return sb.ToString();
    }
}
