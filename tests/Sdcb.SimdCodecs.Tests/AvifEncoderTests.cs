using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;
using Xunit;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The public AVIF encoder: what its files decode to (lossless pixels exactly), alpha, metadata, orientation, planes and
/// animations, its limits, and that its bytes depend on neither the vector tier nor the number of threads.
/// </summary>
public sealed class AvifEncoderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A picture with smooth, sharp and noisy parts in any format; 8-bit formats narrow the 16-bit one.</summary>
    private static byte[] Pixels(int w, int h, PixelFormat format, int seed = 0, bool opaque = false)
    {
        var rgba = new byte[w * h * 8];
        var random = new Random(seed);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int noise = (x / 16 + y / 16) % 3 == 0 ? random.Next(-3000, 3000) : 0;
                int edge = (x + seed) / 11 % 2 * 9000;
                var p = rgba.AsSpan((y * w + x) * 8);
                BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)Math.Clamp(x * 50000 / w + noise + edge, 0, 65535));
                BinaryPrimitives.WriteUInt16LittleEndian(p[2..], (ushort)Math.Clamp(y * 60000 / h + noise, 0, 65535));
                BinaryPrimitives.WriteUInt16LittleEndian(p[4..], (ushort)Math.Clamp(40000 - x * 30000 / w + edge, 0, 65535));
                BinaryPrimitives.WriteUInt16LittleEndian(p[6..], opaque ? ushort.MaxValue : (ushort)((x * 5 + y * 3) % 256 * 257));
            }
        }
        var result = new byte[w * h * format.BytesPerPixel];
        PixelConverter.Convert(rgba, 0, PixelFormat.Rgba64, result, 0, format, w, h);
        return result;
    }

    private static byte[] DecodeTo(byte[] file, PixelFormat format, DecodeOptions? options = null)
    {
        ImageCodecs.TryReadInfo(file, out var info).ShouldBeTrue();
        var result = new byte[info.Width * info.Height * format.BytesPerPixel];
        AvifImageDecoder.TryDecodeInto(file, result, 0, format, options, Ct).ShouldBeTrue();
        return result;
    }

    private static TimeSpan? Duration(IImageFrameReader reader, int index)
    {
        reader.TryGetFrameInfo(index, out var frame).ShouldBeTrue();
        return frame.Duration;
    }

    private static double Psnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++) sum += (a[i] - b[i]) * (a[i] - b[i]);
        return sum == 0 ? 99 : 10 * Math.Log10(255.0 * 255 * a.Length / sum);
    }

    public static TheoryData<PixelFormat> EightBitFormats => [PixelFormat.Rgb24, PixelFormat.Bgr24, PixelFormat.Rgba32, PixelFormat.Bgra32, PixelFormat.Gray8, PixelFormat.GrayAlpha16];

    [Theory]
    [MemberData(nameof(EightBitFormats))]
    public void Lossless_eight_bit_pixels_come_back_exactly(PixelFormat format)
    {
        foreach (var (w, h) in ((int, int)[])[(67, 45), (1, 1), (130, 9)])
        {
            byte[] pixels = Pixels(w, h, format);
            foreach (int effort in (int[])[1, 4])
                DecodeTo(AvifEncoder.Encode(pixels, w, h, format, new() { Lossless = true, Effort = effort }, 0, Ct), format).ShouldBe(pixels, $"{format} {w}x{h}");
        }
    }

    /// <summary>
    /// The final pass of a lossless encode reproduces the search's reconstruction, frame edges included: a block the search
    /// found to need no residual is coded without one, so any difference would be a loss.
    /// </summary>
    [Fact]
    public void Lossless_final_pass_equals_the_search()
    {
        foreach (var format in (AvifSubsampling[])[AvifSubsampling.Yuv400, AvifSubsampling.Yuv420, AvifSubsampling.Yuv422, AvifSubsampling.Yuv444])
        {
            for (int i = 0; i < 12; i++)
            {
                int w = 57 + i * 13, h = 133 - i * 9, chroma = format == AvifSubsampling.Yuv400 ? 0 : w * h;
                // Diagonal bands between patches of noise: small blocks that the pixels above and to the right predict exactly.
                var random = new Random(i);
                int[] bands = [.. Enumerable.Range(0, w + h).Select(_ => random.Next(30, 220))];
                ushort[] Plane(int slope) => [.. Enumerable.Range(0, w * h).Select(k =>
                {
                    int x = k % w, y = k / w;
                    return (ushort)((x / 24 + y / 24) % 4 == slope ? random.Next(256) : bands[(x + y) / (3 + i % 5)]);
                })];
                ushort[] y = Plane(1);
                byte[] file = AvifEncoder.EncodePlanes(y, Plane(2).AsSpan(0, chroma), Plane(3).AsSpan(0, chroma), w, h, 8, MatrixCoefficients.BT709,
                    new() { Lossless = true, Subsampling = format, Effort = i % 10, VerifySearch = true }, Ct);
                AvifDecoder.DecodePlanes(file, AvifContainer.Parse(file)).Y.AsSpan(0, y.Length).ToArray().ShouldBe(y, $"{format} {w}x{h}");
            }
        }
    }

    [Fact]
    public void Lossless_sixteen_bit_pixels_keep_their_top_twelve_bits()
    {
        const int w = 50, h = 38;
        byte[] pixels = Pixels(w, h, PixelFormat.Rgba64);
        byte[] decoded = DecodeTo(AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba64, new() { Lossless = true }, 0, Ct), PixelFormat.Rgba64);
        for (int i = 0; i < pixels.Length; i += 2)
        {
            int source = BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(i));
            int twelve = (int)(source * 4095f / 65535f + 0.5f);
            ((BinaryPrimitives.ReadUInt16LittleEndian(decoded.AsSpan(i)) * 4095 + 32767) / 65535).ShouldBe(twelve);
        }
        // What was decoded is stored exactly from then on.
        DecodeTo(AvifEncoder.Encode(decoded, w, h, PixelFormat.Rgba64, new() { Lossless = true }, 0, Ct), PixelFormat.Rgba64).ShouldBe(decoded);
    }

    [Theory]
    [InlineData(AvifSubsampling.Yuv420)]
    [InlineData(AvifSubsampling.Yuv422)]
    [InlineData(AvifSubsampling.Yuv444)]
    public void Quality_trades_size_for_error(AvifSubsampling subsampling)
    {
        const int w = 160, h = 120;
        byte[] pixels = Pixels(w, h, PixelFormat.Rgb24);
        foreach (int depth in (int[])[8, 10, 12])
        {
            int size = 0;
            double psnr = 0;
            foreach (int quality in (int[])[10, 50, 90])
            {
                byte[] file = AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgb24, new() { Quality = quality, Subsampling = subsampling, BitDepth = depth }, 0, Ct);
                double q = Psnr(pixels, DecodeTo(file, PixelFormat.Rgb24));
                file.Length.ShouldBeGreaterThan(size, $"{subsampling} {depth} {quality}");
                q.ShouldBeGreaterThan(psnr, $"{subsampling} {depth} {quality}");
                (size, psnr) = (file.Length, q);
                AvifImageDecoder.TryReadPlanarInfo(file, out var info).ShouldBeTrue();
                info.BitDepth.ShouldBe(depth);
            }
            psnr.ShouldBeGreaterThan(subsampling == AvifSubsampling.Yuv444 ? 38 : 30);
        }
    }

    [Fact]
    public void Alpha_is_exact_by_default_and_dropped_when_opaque()
    {
        const int w = 90, h = 70;
        byte[] pixels = Pixels(w, h, PixelFormat.Rgba32), decoded = DecodeTo(AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba32, cancellationToken: Ct), PixelFormat.Rgba32);
        for (int i = 3; i < pixels.Length; i += 4) decoded[i].ShouldBe(pixels[i]);

        byte[] opaque = AvifEncoder.Encode(Pixels(w, h, PixelFormat.Rgba32, opaque: true), w, h, PixelFormat.Rgba32, cancellationToken: Ct);
        AvifDecoder.ReadInfo(opaque).HasAlpha.ShouldBeFalse();
        AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba32, new() { AlphaQuality = 20 }, 0, Ct).Length
            .ShouldBeLessThan(AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba32, cancellationToken: Ct).Length);
    }

    [Fact]
    public void Premultiplied_storage_decodes_to_the_same_look()
    {
        const int w = 90, h = 70;
        byte[] pixels = Pixels(w, h, PixelFormat.Rgba32);
        var options = new AvifEncodeOptions { PremultiplyAlpha = true, Lossless = true };
        byte[] file = AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba32, options, 0, Ct);
        AvifContainer.Parse(file).IsPremultiplied.ShouldBeTrue();
        byte[] expected = new byte[pixels.Length];
        PixelConverter.Convert(pixels, 0, PixelFormat.Rgba32, expected, 0, PixelFormat.Rgba32Premultiplied, w, h);
        byte[] actual = DecodeTo(file, PixelFormat.Rgba32Premultiplied);
        for (int i = 0; i < expected.Length; i++) Math.Abs(actual[i] - expected[i]).ShouldBeLessThanOrEqualTo(1);
    }

    [Fact]
    public void Metadata_colour_and_light_level_are_written()
    {
        const int w = 40, h = 30;
        byte[] icc = [.. Enumerable.Range(0, 300).Select(i => (byte)i)], xmp = Encoding.UTF8.GetBytes("<x:xmpmeta/>");
        byte[] exif = MetadataTests.ExifBlock(littleEndian: false, orientation: 1);
        byte[] file = AvifEncoder.Encode(Pixels(w, h, PixelFormat.Rgb48), w, h, PixelFormat.Rgb48, new()
        {
            IccProfile = icc, Exif = exif, Xmp = xmp, ContentLight = new(1000, 400),
            Color = new ColorEncoding { Primaries = ColorPrimaries.BT2020, Transfer = TransferFunction.Pq },
        }, 0, Ct);
        ImageCodecs.TryReadMetadata(file, out var metadata).ShouldBeTrue();
        metadata.Icc.ToArray().ShouldBe(icc);
        metadata.Exif.ToArray().ShouldBe(exif);
        metadata.Xmp.ToArray().ShouldBe(xmp);
        using var image = ImageCodecs.Decode(file, cancellationToken: Ct);
        image.ColorEncoding.Primaries.ShouldBe(ColorPrimaries.BT2020);
        image.ColorEncoding.Transfer.ShouldBe(TransferFunction.Pq);
        image.SampleFormat.ShouldBe(SampleFormat.UInt16);
        AvifImageDecoder.TryReadPlanarInfo(file, out var info).ShouldBeTrue();
        info.BitDepth.ShouldBe(10);
        var container = AvifContainer.Parse(file);
        container.NclxColour!.Value.MatrixCoefficients.ShouldBe(9);
        container.ContentLightLevel.ShouldNotBeNull();

        // A profile alone leaves the colour to it: no codepoints are made up.
        AvifContainer.Parse(AvifEncoder.Encode(Pixels(w, h, PixelFormat.Rgb24), w, h, PixelFormat.Rgb24, new() { IccProfile = icc }, 0, Ct)).NclxColour.ShouldBeNull();
    }

    [Fact]
    public void Orientation_is_applied_by_readers_and_the_exif_says_normal()
    {
        const int w = 37, h = 22;
        byte[] pixels = Pixels(w, h, PixelFormat.Rgba32);
        for (int o = 1; o <= 8; o++)
        {
            byte[] exif = MetadataTests.ExifBlock(orientation: o);
            bool swaps = o >= 5;
            byte[] expected = new byte[pixels.Length];
            PixelTransform.Orient(pixels, w, h, 0, PixelFormat.Rgba32, (ImageOrientation)o, expected, 0);
            byte[] still = AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba32, new() { Lossless = true, Exif = exif, Effort = 1 }, 0, Ct);
            byte[] animation = AvifEncoder.EncodeAnimation([new(pixels, TimeSpan.FromMilliseconds(50)), new(pixels, TimeSpan.FromMilliseconds(50))], w, h,
                PixelFormat.Rgba32, new() { Lossless = true, Exif = exif, Effort = 1 }, Ct);
            foreach (byte[] file in (byte[][])[still, animation])
            {
                ImageCodecs.TryReadInfo(file, out var info).ShouldBeTrue();
                (info.Width, info.Height).ShouldBe(swaps ? (h, w) : (w, h));
                DecodeTo(file, PixelFormat.Rgba32).ShouldBe(expected, $"orientation {o}");
                ImageCodecs.TryReadMetadata(file, out var metadata).ShouldBeTrue();
                metadata.Exif.ToArray().ShouldBe(MetadataTests.ExifBlock(orientation: 1));
            }
            exif.ShouldBe(MetadataTests.ExifBlock(orientation: o)); // the caller's block is not touched
        }
    }

    [Theory]
    [InlineData(AvifSubsampling.Yuv420, 8)]
    [InlineData(AvifSubsampling.Yuv422, 10)]
    [InlineData(AvifSubsampling.Yuv444, 12)]
    [InlineData(AvifSubsampling.Yuv400, 10)]
    public void Planes_come_back_exactly_when_lossless(AvifSubsampling subsampling, int depth)
    {
        const int w = 61, h = 43;
        int cw = subsampling is AvifSubsampling.Yuv444 ? w : (w + 1) / 2, ch = subsampling is AvifSubsampling.Yuv420 ? (h + 1) / 2 : h;
        var random = new Random(depth);
        ushort[] Plane(int n) => [.. Enumerable.Range(0, n).Select(i => (ushort)((i * 7 + random.Next(40)) % (1 << depth)))];
        ushort[] y = Plane(w * h), cb = subsampling == AvifSubsampling.Yuv400 ? [] : Plane(cw * ch), cr = subsampling == AvifSubsampling.Yuv400 ? [] : Plane(cw * ch);
        byte[] file = AvifEncoder.EncodePlanes(y, cb, cr, w, h, depth, MatrixCoefficients.BT709, new() { Lossless = true, Subsampling = subsampling }, Ct);
        if (subsampling == AvifSubsampling.Yuv400)
        {
            // TryDecodePlanes declines a picture without chroma.
            AvifDecoder.DecodePlanes(file, AvifContainer.Parse(file)).Y.AsSpan(0, y.Length).ToArray().ShouldBe(y);
            return;
        }
        ushort[] y2 = new ushort[y.Length], cb2 = new ushort[cb.Length], cr2 = new ushort[cr.Length];
        AvifImageDecoder.TryDecodePlanes(file, y2, cb2, cr2, Ct).ShouldBeTrue();
        y2.ShouldBe(y);
        cb2.ShouldBe(cb);
        cr2.ShouldBe(cr);
    }

    [Fact]
    public void Animations_keep_frames_durations_and_loops()
    {
        const int w = 72, h = 56;
        foreach (var format in (PixelFormat[])[PixelFormat.Rgb24, PixelFormat.Rgba32])
        {
            var frames = Enumerable.Range(0, 7).Select(i => new AvifAnimationFrame(Pixels(w, h, format, i), TimeSpan.FromMilliseconds(20 + i / 2 * 15))).ToArray();
            foreach (int loops in (int[])[0, 1, 3])
            {
                byte[] file = AvifEncoder.EncodeAnimation(frames, w, h, format, new() { Lossless = true, Effort = 1, LoopCount = loops, MaxKeyframeDistance = 3 }, Ct);
                ImageCodecs.TryOpenFrames(file, out var reader).ShouldBeTrue();
                using (reader)
                {
                    reader.FrameCount.ShouldBe(frames.Length);
                    reader.LoopCount.ShouldBe(loops);
                    foreach (int i in (int[])[6, 2, 4, 0, 1, 3, 5]) // out of order, so that seeking starts at the key frames
                    {
                        reader.TryDecodeFrame(i, out var image, cancellationToken: Ct).ShouldBeTrue();
                        using (image)
                        {
                            var pixels = new byte[w * h * format.BytesPerPixel];
                            PixelConverter.TryConvert(image, pixels, 0, format);
                            pixels.ShouldBe(frames[i].Pixels.ToArray(), $"{format} frame {i}");
                        }
                        Duration(reader, i).ShouldBe(frames[i].Duration);
                    }
                }
                // Readers without sequence support see the first frame.
                DecodeTo(file, format).ShouldBe(frames[0].Pixels.ToArray());
            }
        }
    }

    [Fact]
    public void Inter_frames_cost_far_less_than_key_frames()
    {
        const int w = 192, h = 128;
        byte[] wide = Pixels(w + 40, h, PixelFormat.Rgb24);
        byte[] Pan(int dx)
        {
            var frame = new byte[w * h * 3];
            for (int y = 0; y < h; y++) wide.AsSpan((y * (w + 40) + dx) * 3, w * 3).CopyTo(frame.AsSpan(y * w * 3));
            return frame;
        }
        var frames = Enumerable.Range(0, 10).Select(i => new AvifAnimationFrame(Pan(i * 3), TimeSpan.FromMilliseconds(40))).ToArray();
        int inter = AvifEncoder.EncodeAnimation(frames, w, h, PixelFormat.Rgb24, null, Ct).Length;
        int intra = AvifEncoder.EncodeAnimation(frames, w, h, PixelFormat.Rgb24, new() { MaxKeyframeDistance = 1 }, Ct).Length;
        inter.ShouldBeLessThan(intra / 3);
    }

    [Fact]
    public void Bytes_do_not_depend_on_the_vector_tier_or_the_threads()
    {
        const int w = 1100, h = 200; // two tile columns
        int tier = Av1ForwardTransform.MaxLanes;
        byte[] pixels = Pixels(w, h, PixelFormat.Rgba64);
        AvifAnimationFrame[] frames = [new(pixels, TimeSpan.FromMilliseconds(10)), new(Pixels(w, h, PixelFormat.Rgba64, 2), TimeSpan.FromMilliseconds(10))];
        byte[][] Encode(int threads) =>
        [
            AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba64, new() { Effort = 5, MaxDegreeOfParallelism = threads }, 0, Ct),
            AvifEncoder.EncodeAnimation(frames, w, h, PixelFormat.Rgba64, new() { Effort = 3, BitDepth = 8, MaxDegreeOfParallelism = threads }, Ct),
        ];
        byte[][] expected = Encode(0);
        foreach (int lanes in (int[])[8, 4, 1])
        {
            if (lanes > tier) continue;
            try
            {
                Av1ForwardTransform.MaxLanes = lanes;
                Encode(1).ShouldBe(expected, $"{lanes} lanes");
            }
            finally
            {
                Av1ForwardTransform.MaxLanes = tier;
            }
        }
    }

    [Fact]
    public void Sessions_write_stills_and_animations_with_the_frames_metadata()
    {
        const int w = 33, h = 21;
        byte[] a = Pixels(w, h, PixelFormat.Bgr24), b = Pixels(w, h, PixelFormat.Rgba32, 3), exif = MetadataTests.ExifBlock();
        var output = new ArrayBufferWriter<byte>();
        using (var session = ImageCodecs.CreateEncoder(ImageFormat.Avif, output, new AvifEncodeOptions { Lossless = true, LoopCount = 2 }))
        {
            session.IsStreaming.ShouldBeFalse();
            session.AddFrame(w, h, PixelFormat.Bgr24, metadata: new() { Exif = exif }).WriteRows(a, h, cancellationToken: Ct);
            session.AddFrame(w, h, PixelFormat.Rgba32, duration: TimeSpan.FromSeconds(1.5)).WriteRows(b, h, cancellationToken: Ct);
            session.Commit(Ct);
        }
        ImageCodecs.TryOpenFrames(output.WrittenMemory, out var reader).ShouldBeTrue();
        using (reader)
        {
            reader.LoopCount.ShouldBe(2);
            (Duration(reader, 0), Duration(reader, 1)).ShouldBe(((TimeSpan?)TimeSpan.FromMilliseconds(100), (TimeSpan?)TimeSpan.FromSeconds(1.5)));
            var pixels = new byte[w * h * 4];
            reader.TryDecodeFrameInto(1, pixels, 0, PixelFormat.Rgba32, cancellationToken: Ct).ShouldBeTrue();
            pixels.ShouldBe(b);
        }
        ImageCodecs.TryReadMetadata(output.WrittenSpan, out var metadata).ShouldBeTrue();
        metadata.Exif.ToArray().ShouldBe(exif);

        using var image = ImageCodecs.Decode(ImageCodecs.Encode(a, w, h, PixelFormat.Bgr24, ImageFormat.Avif, options: new AvifEncodeOptions { Lossless = true }, cancellationToken: Ct), cancellationToken: Ct);
        using var stream = new MemoryStream();
        ImageCodecs.Encode(image, ImageFormat.Avif, stream, new AvifEncodeOptions { Lossless = true }, Ct);
        DecodeTo(stream.ToArray(), PixelFormat.Bgr24).ShouldBe(a);
    }

    [Fact]
    public void Bad_arguments_and_cancellation_throw()
    {
        byte[] pixels = new byte[8 * 8 * 3];
        void Bad<T>(AvifEncodeOptions options) where T : Exception => Should.Throw<T>(() => AvifEncoder.Encode(pixels, 8, 8, PixelFormat.Rgb24, options, 0, Ct));
        Bad<ArgumentOutOfRangeException>(new() { Quality = 101 });
        Bad<ArgumentOutOfRangeException>(new() { Effort = 10 });
        Bad<ArgumentOutOfRangeException>(new() { AlphaQuality = -1 });
        Bad<ArgumentOutOfRangeException>(new() { BitDepth = 9 });
        Bad<ArgumentOutOfRangeException>(new() { LoopCount = -1 });
        Bad<ArgumentOutOfRangeException>(new() { Subsampling = (AvifSubsampling)9 });
        Bad<ArgumentException>(new() { Lossless = true, Subsampling = AvifSubsampling.Yuv420 });
        Should.Throw<ArgumentException>(() => AvifEncoder.Encode(pixels, 9, 8, PixelFormat.Rgb24, cancellationToken: Ct));
        Should.Throw<ArgumentException>(() => AvifEncoder.Encode(pixels, 0, 8, PixelFormat.Rgb24, cancellationToken: Ct));
        Should.Throw<ArgumentException>(() => AvifEncoder.Encode(pixels, 65536, 1, PixelFormat.Rgb24, cancellationToken: Ct));
        Should.Throw<ArgumentException>(() => AvifEncoder.EncodeAnimation([], 8, 8, PixelFormat.Rgb24, cancellationToken: Ct));
        Should.Throw<ArgumentException>(() => AvifEncoder.EncodeAnimation([new(pixels, TimeSpan.FromSeconds(-1))], 8, 8, PixelFormat.Rgb24, cancellationToken: Ct));
        Should.Throw<ArgumentException>(() => AvifEncoder.EncodePlanes(new ushort[64], new ushort[16], new ushort[16], 8, 8, 8, MatrixCoefficients.Identity, cancellationToken: Ct));
        Should.Throw<ArgumentException>(() => AvifEncoder.EncodePlanes([.. Enumerable.Repeat((ushort)256, 64)], new ushort[16], new ushort[16], 8, 8, 8, MatrixCoefficients.BT709, cancellationToken: Ct));
        Should.Throw<OperationCanceledException>(() => AvifEncoder.Encode(pixels, 8, 8, PixelFormat.Rgb24, cancellationToken: new CancellationToken(true)));
    }

    /// <summary>The container as libavif reads it: the properties and metadata, alpha, and an animation's timing.</summary>
    [Fact]
    public void Libavif_reads_every_property()
    {
        AvifNativeDecoder.RequireOrSkip();
        const int w = 53, h = 31;
        byte[] icc = [.. Enumerable.Range(0, 200).Select(i => (byte)(i * 3))], xmp = "<x/>"u8.ToArray(), exif = MetadataTests.ExifBlock(orientation: 1);
        byte[] pixels = Pixels(w, h, PixelFormat.Rgba32);
        var hdr = new ColorEncoding { Primaries = ColorPrimaries.BT2020, Transfer = TransferFunction.Hlg };
        for (int o = 1; o <= 8; o++)
        {
            byte[] file = AvifEncoder.Encode(pixels, w, h, PixelFormat.Rgba32, new()
            {
                Exif = exif, Xmp = xmp, IccProfile = icc, Color = hdr, Orientation = (ImageOrientation)o, ContentLight = new(900, 300), PremultiplyAlpha = o == 2,
            }, 0, Ct);
            var r = AvifNativeDecoder.Decode(file);
            (r.Width, r.Height, r.Depth, r.YuvFormat, r.FullRange).ShouldBe((w, h, 8, 3, true));
            (r.Primaries, r.Transfer, r.Matrix).ShouldBe((9, 18, 9));
            (r.MaxCll, r.MaxPall).ShouldBe((900, 300));
            r.Icc.ShouldBe(icc);
            r.Xmp.ShouldBe(xmp);
            r.Exif.ShouldBe(exif);
            r.Premultiplied.ShouldBe(o == 2);
            (r.Irot, r.Imir).ShouldBe(AvifWriter.Transforms((ImageOrientation)o));
            r.Frames[0].Alpha.ShouldBe([.. Enumerable.Range(0, w * h).Select(i => (ushort)pixels[i * 4 + 3])]);
        }

        AvifAnimationFrame[] frames = [.. Enumerable.Range(0, 5).Select(i => new AvifAnimationFrame(Pixels(w, h, PixelFormat.Rgba32, i), TimeSpan.FromMilliseconds(30 + 10 * i)))];
        foreach (int loops in (int[])[0, 1, 4])
        {
            var r = AvifNativeDecoder.Decode(AvifEncoder.EncodeAnimation(frames, w, h, PixelFormat.Rgba32, new() { LoopCount = loops, Exif = exif, Xmp = xmp }, Ct));
            r.RepetitionCount.ShouldBe(loops - 1); // -1: infinite; otherwise the plays after the first
            r.Frames.Select(f => Math.Round(f.DurationSeconds * 1000)).ShouldBe([30, 40, 50, 60, 70]);
            for (int i = 0; i < 5; i++)
            {
                var source = frames[i].Pixels;
                r.Frames[i].Alpha.ShouldBe([.. Enumerable.Range(0, w * h).Select(k => (ushort)source.Span[k * 4 + 3])], $"frame {i}");
            }
        }
    }
}
