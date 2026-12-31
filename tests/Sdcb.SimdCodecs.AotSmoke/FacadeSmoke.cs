using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif;
using Sdcb.SimdCodecs.Bmp;
using Sdcb.SimdCodecs.Gif;
using Sdcb.SimdCodecs.Heif;
using Sdcb.SimdCodecs.Ico;
using Sdcb.SimdCodecs.Jpeg;
using Sdcb.SimdCodecs.Png;
using Sdcb.SimdCodecs.Pnm;
using Sdcb.SimdCodecs.Qoi;
using Sdcb.SimdCodecs.Webp;
using Sdcb.SimdCodecs.Tiff;

namespace Sdcb.SimdCodecs.AotSmoke;

/// <summary>
/// Every entry point of the <c>SimdCodecs</c> facade on one image of each registered format. The
/// facade binds each codec's static members into delegates, which is exactly what an ahead-of-time
/// compiler can get wrong (Mono AOT on browser-wasm once trapped with "function signature mismatch"
/// on the first call), so this runs under NativeAOT and Mono AOT and must print what the JIT prints.
/// </summary>
internal static class FacadeSmoke
{
    public static async Task<int> RunAsync()
    {
        var count = 0;
        foreach (var (label, data) in await SamplesAsync())
        {
            Exercise(label, data);
            count++;
        }

        Check(!ImageCodecs.CanDecode("not an image"u8), "garbage", "CanDecode");
        return count + Heif() + await V2Async() + await StreamingAsync();
    }

    /// <summary>
    /// The 2.0 entry points, each through its registry delegate: options, metadata, thumbnail, closest size, the
    /// session API, 16-bit and premultiplied output, and every built-in encoder through the encoder registry.
    /// </summary>
    private static async Task<int> V2Async()
    {
        const int w = 37, h = 23;
        var rgb = Program.Pattern(w, h);
        var png = ImageCodecs.Encode(rgb, w, h, PixelFormat.Rgb24, ImageFormat.Png,
            metadata: new ImageMetadata { Icc = new byte[] { 1, 2, 3 } });
        var jpeg = ImageCodecs.Encode(rgb, w, h, PixelFormat.Rgb24, ImageFormat.Jpeg);

        Check(ImageCodecs.TryGetClosestSize(jpeg, 10, 6, out var cw, out var ch, out var scale), "v2", "TryGetClosestSize");
        Check(ImageCodecs.TryReadMetadata(png, out var metadata) && metadata.Icc.Length == 3, "v2", "TryReadMetadata");
        Check(!ImageCodecs.TryDecodeThumbnail(png, out _), "v2", "TryDecodeThumbnail");
        Check(!ImageCodecs.TryReadPlanarInfo(png, out _), "v2", "TryReadPlanarInfo");

        Check(ImageCodecs.TryDecode(jpeg, out var scaled, new DecodeOptions { ScaleDenominator = scale }), "v2", "TryDecode scaled");
        Check(ImageCodecs.TryDecode(png, out var region, new DecodeOptions { Region = new PixelRect(3, 4, 10, 7) }), "v2", "TryDecode region");
        var wide = new byte[w * h * 8];
        Check(ImageCodecs.TryDecodeInto(png, wide, 0, PixelFormat.Rgba64), "v2", "TryDecodeInto Rgba64");
        var pre = new byte[w * h * 4];
        Check(ImageCodecs.TryDecodeInto(png, pre, 0, PixelFormat.Bgra32Premultiplied), "v2", "TryDecodeInto Bgra32Premultiplied");

        using var session = ImageDecoder.Open(new MemoryStream(png));
        using var frame = session.GetFrame(0).Decode();
        var crop = new byte[5 * 5 * 3];
        session.GetFrame(0).CopyPixels(new PixelRect(1, 1, 5, 5), PixelFormat.Bgr24, crop, 0);

        // A session over a non-seekable stream: opened asynchronously, decoded asynchronously; forward-only, copied.
        using (var piped = await ImageDecoder.OpenAsync(new ForwardStream(png), leaveOpen: false, forwardOnly: false))
        using (var streamed = await piped.GetFrame(0).DecodeAsync())
            Check(streamed.Pixels.SequenceEqual(frame.Pixels), "v2", "ImageDecoder.OpenAsync + DecodeAsync");
        var copied = new byte[w * h * 4];
        var expectedCopy = new byte[w * h * 4];
        await session.GetFrame(0).CopyPixelsAsync(null, PixelFormat.Rgba32, expectedCopy, 0);
        using (var forward = ImageDecoder.Open(new ForwardStream(png), leaveOpen: false, forwardOnly: true))
            forward.GetFrame(0).CopyPixels(null, PixelFormat.Rgba32, copied, 0);
        Check(copied.AsSpan().SequenceEqual(expectedCopy), "v2", "ImageDecoder.Open forward-only + CopyPixels");

        var oriented = Oriented(rgb, w, h);

        var encoded = new List<string>();
        foreach (var format in new[] { ImageFormat.Png, ImageFormat.Jpeg, ImageFormat.Tiff, ImageFormat.Webp, ImageFormat.Avif,
                     ImageFormat.Gif, ImageFormat.Bmp, ImageFormat.Ico, ImageFormat.Qoi, ImageFormat.Pnm })
        {
            Check(ImageCodecs.IsEncodable(format), "v2", $"IsEncodable {format}");
            var file = ImageCodecs.Encode(rgb, w, h, PixelFormat.Bgr24, format);
            Check(ImageCodecs.DetectFormat(file) == format, "v2", $"Encode {format}");
            // The raw-pixel overloads into a buffer writer and into a stream write the bytes the byte[] one returns.
            var writer = new System.Buffers.ArrayBufferWriter<byte>();
            ImageCodecs.Encode(rgb, w, h, PixelFormat.Bgr24, format, writer);
            Check(writer.WrittenSpan.SequenceEqual(file), "v2", $"Encode {format} to IBufferWriter");
            using var sink = new MemoryStream();
            ImageCodecs.Encode(rgb, w, h, PixelFormat.Bgr24, format, sink, stride: w * 3);
            Check(sink.ToArray().AsSpan().SequenceEqual(file), "v2", $"Encode {format} to Stream");
            encoded.Add($"{format}={Hash(file)}/{ImageCodecs.GetClosestInputFormat(format, PixelFormat.Rgba64)}");
        }

        // Several frames to the PNG encoder through the session: an APNG, opened again through the facade.
        var apng = new System.Buffers.ArrayBufferWriter<byte>();
        using (var animation = ImageCodecs.CreateEncoder(ImageFormat.Png, apng, new PngWriteOptions { LoopCount = 3, Animation = true }))
        {
            for (var f = 0; f < 3; f++)
            {
                var copy = (byte[])rgb.Clone();
                copy[f * 3] ^= 0x40;
                animation.AddFrame(w, h, PixelFormat.Rgb24, duration: TimeSpan.FromMilliseconds(40 + f)).WriteRows(copy, h, 0);
            }
            animation.Commit();
        }
        Check(ImageCodecs.TryOpenFrames(apng.WrittenMemory, out var apngFrames), "v2", "TryOpenFrames (APNG session)");
        using (apngFrames)
            Check(apngFrames.FrameCount == 3 && apngFrames.LoopCount == 3, "v2", "APNG frames");
        encoded.Add($"apng-session={Hash(apng.WrittenSpan.ToArray())}");

        // The same to the AVIF encoder: a key frame and inter frames.
        var avis = new System.Buffers.ArrayBufferWriter<byte>();
        using (var animation = ImageCodecs.CreateEncoder(ImageFormat.Avif, avis, new AvifEncodeOptions { LoopCount = 2 }))
        {
            for (var f = 0; f < 3; f++)
            {
                var copy = (byte[])rgb.Clone();
                copy[f * 3] ^= 0x40;
                animation.AddFrame(w, h, PixelFormat.Rgb24, duration: TimeSpan.FromMilliseconds(40 + f)).WriteRows(copy, h, 0);
            }
            animation.Commit();
        }
        Check(ImageCodecs.TryOpenFrames(avis.WrittenMemory, out var avisFrames), "v2", "TryOpenFrames (AVIF session)");
        using (avisFrames)
            Check(avisFrames.FrameCount == 3 && avisFrames.LoopCount == 2, "v2", "AVIF frames");
        encoded.Add($"avis-session={Hash(avis.WrittenSpan.ToArray())}");
        Console.WriteLine($"facade v2 closest={cw}x{ch}/{scale} scaled={scaled.Width}x{scaled.Height} region={region.Width}x{region.Height}" +
            $"	{Hash(Pixels(scaled))} {Hash(Pixels(region))} {Hash(wide)} {Hash(pre)} {Hash(Pixels(frame))} {Hash(crop)}");
        Console.WriteLine($"facade v2-encode	{string.Join(' ', encoded)}");
        Console.WriteLine($"facade v2-orient	{oriented}");
        return 1;
    }

    /// <summary>
    /// <see cref="DecodeOptions.ApplyOrientation"/> on a PNG and a JPEG whose Exif says Rotate90 (6), through TryDecode,
    /// TryDecodeInto, Decode to a format and the session API: every result is the stored decode turned by
    /// <see cref="PixelTransform"/>, at the swapped size.
    /// </summary>
    private static string Oriented(byte[] rgb, int w, int h)
    {
        // A little-endian TIFF header and an IFD0 of one entry: Orientation (0x0112), SHORT, count 1, value 6.
        byte[] exif = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        var hashes = new List<string>();
        foreach (var format in new[] { ImageFormat.Png, ImageFormat.Jpeg })
        {
            var label = $"orient {format}";
            var file = ImageCodecs.Encode(rgb, w, h, PixelFormat.Rgb24, format, metadata: new ImageMetadata { Exif = exif });
            Check(ImageCodecs.TryReadInfo(file, out var info) && info.Orientation == ImageOrientation.Rotate90, label, "TryReadInfo");
            var options = new DecodeOptions { ApplyOrientation = true };
            Check(options.GetOutputSize(info) == (h, w), label, "GetOutputSize");

            Check(ImageCodecs.TryDecode(file, out var stored), label, "TryDecode stored");
            using var expected = PixelTransform.Orient(stored, info.Orientation);
            stored.Dispose();
            Check(ImageCodecs.TryDecode(file, out var image, options), label, "TryDecode oriented");
            using (image)
                Check(image.Width == h && image.Height == w && image.Pixels.SequenceEqual(expected.Pixels), label, "TryDecode oriented pixels");

            var rgbOut = new byte[w * h * 3];
            Check(ImageCodecs.TryDecodeInto(file, rgbOut, 0, PixelFormat.Rgb24, options), label, "TryDecodeInto oriented");
            Check(rgbOut.AsSpan().SequenceEqual(expected.Pixels), label, "TryDecodeInto oriented pixels");
            using (var buffer = ImageCodecs.Decode(file, PixelFormat.Rgb24, options))
                Check(buffer.Width == h && buffer.Pixels.SequenceEqual(expected.Pixels), label, "Decode Rgb24 oriented");
            using (var session = ImageDecoder.Open(file))
            using (var frame = session.GetFrame(0).Decode(options))
                Check(frame.Pixels.SequenceEqual(expected.Pixels), label, "ImageFrame.Decode oriented");
            using (var region = ImageCodecs.Decode(file, options with { Region = new PixelRect(2, 3, 5, 4) }))
                Check(region.Width == 5 && region.Height == 4, label, "Decode oriented region");
            hashes.Add($"{format}={Hash(expected.Pixels.ToArray())}");
        }
        return string.Join(' ', hashes);
    }

    private static void Exercise(string label, byte[] data)
    {
        Check(ImageCodecs.CanDecode(data), label, "CanDecode");
        Check(ImageCodecs.TryReadInfo(data, out var info), label, "TryReadInfo");
        Check(ImageCodecs.TryDecode(data, out var image), label, "TryDecode");
        var rgba = new byte[info.Width * info.Height * 4];
        // Float samples (PFM) have no 8-bit layout without a tone policy: TryDecodeInto says no.
        Check(ImageCodecs.TryDecodeInto(data, rgba, 0, PixelFormat.Rgba32) == (info.SampleFormat != SampleFormat.Float32), label, "TryDecodeInto Rgba32");
        // The throwing forms: Decode is TryDecode's image; Decode to a format is TryReadInfo + TryDecodeInto in one call.
        using (var decoded = ImageCodecs.Decode(data))
            Check(Hash(Pixels(decoded)) == Hash(Pixels(image)), label, "Decode");
        if (info.SampleFormat != SampleFormat.Float32)
        {
            using var buffer = ImageCodecs.Decode(data, PixelFormat.Rgba32);
            Check(buffer.Pixels.SequenceEqual(rgba), label, "Decode Rgba32");
        }
        else
        {
            Check(Throws<NotSupportedException>(() => ImageCodecs.Decode(data, PixelFormat.Rgba32)), label, "Decode Rgba32 refuses float");
        }
        // The row reader over a stream that cannot seek, in bands of 5 rows: TryDecodeInto's rows.
        if (info.SampleFormat != SampleFormat.Float32)
            Check(ReadRows(data).AsSpan().SequenceEqual(rgba), label, "OpenRowReader Rgba32");
        // Cut short past its header, the file is corrupt: Decode throws why, TryDecode returns false.
        var cut = data.AsSpan(0, Math.Min(data.Length, 40)).ToArray();
        if (!ImageCodecs.TryDecode(cut, out var cutImage))
            Check(Throws<InvalidDataException>(() => ImageCodecs.Decode(cut)), label, "Decode (truncated)");
        else
            cutImage.Dispose();
        // A scale past every codec's native ones: the box filter (BoxDownscaler's vector kernels), whole and a region.
        var sixteenth = new DecodeOptions { ScaleDenominator = 16 };
        Check(ImageCodecs.TryDecode(data, out var small, sixteenth), label, "TryDecode 1/16");
        Check(ImageCodecs.TryDecode(data, out var smallRegion, sixteenth with { Region = new PixelRect(small.Width / 2, 0, small.Width - small.Width / 2, small.Height) }),
            label, "TryDecode 1/16 region");
        Check(ImageCodecs.TryOpenFrames(data, out var reader), label, "TryOpenFrames");
        using (reader)
        {
            var last = reader.FrameCount - 1;
            Check(reader.TryDecodeFrame(last, out var frame), label, "TryDecodeFrame");
            Check(reader.TryDecodeFrame(last, out var smallFrame, new DecodeOptions { ScaleDenominator = 2 }), label, "TryDecodeFrame 1/2");
            Console.WriteLine(
                $"facade {label} {ImageCodecs.DetectFormat(data)}/{info.Format} {info.Width}x{info.Height}x{info.Channels} {info.SampleFormat} frames={reader.FrameCount}" +
                $"\t{Hash(Pixels(image))} {Hash(rgba)} {Hash(Pixels(frame))} {Hash(Pixels(small))} {Hash(Pixels(smallRegion))} {Hash(Pixels(smallFrame))}");
        }
    }

    /// <summary>
    /// HEIF is not built in (HEVC patents): the facade recognises it, decodes none of it until
    /// <c>ImageCodecs.Register(HeifImageDecoder.Registration)</c>, then serves every entry point. The
    /// registration's delegates are bound by method group in the HEIF package, which is what Mono AOT
    /// must compile correctly. The fixtures are downloaded by Oracle/heif/fetch.sh (run.sh calls it).
    /// </summary>
    private static int Heif()
    {
        var heic = Fixture("synth-screen-testsrc2-1280x720-main8.heic");
        var pq = Fixture("synth-screen-testsrc2-640x360-pq-vui.heic");

        Check(ImageCodecs.DetectFormat(heic) == ImageFormat.Heif, "heif", "DetectFormat (unregistered)");
        Check(!ImageCodecs.IsDecodable(ImageFormat.Heif), "heif", "IsDecodable (unregistered)");
        Check(!ImageCodecs.CanDecode(heic), "heif", "CanDecode (unregistered)");
        Check(!ImageCodecs.TryReadInfo(heic, out _), "heif", "TryReadInfo (unregistered)");
        Check(!ImageCodecs.TryDecode(heic, out _), "heif", "TryDecode (unregistered)");
        Check(!ImageCodecs.TryOpenFrames(heic, out _), "heif", "TryOpenFrames (unregistered)");
        Check(Throws<NotSupportedException>(() => ImageCodecs.Decode(heic)), "heif", "Decode (unregistered)");

        ImageCodecs.Register(HeifImageDecoder.Registration);
        ImageCodecs.Register(HeifImageDecoder.Registration); // idempotent
        Check(ImageCodecs.IsDecodable(ImageFormat.Heif), "heif", "IsDecodable");
        Exercise("heif", heic);

        Check(ImageCodecs.TryReadInfo(heic, out var info), "heif", "TryReadInfo");
        var formats = new List<string>();
        foreach (var format in new[] { PixelFormat.Rgba32, PixelFormat.Bgra32, PixelFormat.Rgb24, PixelFormat.Bgr24, PixelFormat.Gray8 })
        {
            var bpp = format.BytesPerPixel;
            var stride = info.Width * bpp + 3; // padded rows: the stride path
            var pixels = new byte[stride * info.Height];
            Check(ImageCodecs.TryDecodeInto(heic, pixels, stride, format), "heif", $"TryDecodeInto {format}");
            formats.Add($"{format}={Hash(pixels)}");
        }
        // Scaled into a padded destination: each tile boxes its pixels and converts the boxes straight into it.
        var quarter = new DecodeOptions { ScaleDenominator = 4 };
        var (qw, qh) = quarter.GetScaledSize(info.Width, info.Height);
        var boxed = new byte[(qw * 4 + 3) * qh];
        Check(ImageCodecs.TryDecodeInto(heic, boxed, qw * 4 + 3, PixelFormat.Bgra32, quarter), "heif", "TryDecodeInto Bgra32 1/4");
        formats.Add($"Bgra32/4={Hash(boxed)}");

        Console.WriteLine($"facade heif-layouts\t{string.Join(' ', formats)}");

        Check(ImageCodecs.TryDecode(pq, out var hdr), "heif-pq", "TryDecode");
        Check(hdr.ColorEncoding.Transfer == TransferFunction.Pq, "heif-pq", "ColorEncoding");
        Check(!ImageCodecs.TryDecodeInto(pq, new byte[640 * 360 * 4], 0, PixelFormat.Rgba32), "heif-pq", "TryDecodeInto Rgba32 refuses PQ");
        Console.WriteLine($"facade heif-pq {hdr.Width}x{hdr.Height} {hdr.ColorEncoding.Primaries}/{hdr.ColorEncoding.Transfer}\t{Hash(hdr.ToRgba8())}");
        return 2;
    }

    /// <summary>
    /// The stream entry points asynchronously only: <see cref="ImageCodecs.OpenRowReaderAsync"/> on a few formats, and
    /// <see cref="ImageCodecs.CreateEncoder(ImageFormat, Stream, EncodeOptions?, bool)"/> with WriteRowsAsync / CommitAsync
    /// for every built-in encoder, whose bytes must equal the one-call encode's.
    /// </summary>
    private static async Task<int> StreamingAsync()
    {
        const int w = 37, h = 23;
        var rgb = Program.Pattern(w, h);
        var hashes = new List<string>();
        foreach (var format in new[] { ImageFormat.Png, ImageFormat.Jpeg, ImageFormat.Tiff, ImageFormat.Webp, ImageFormat.Gif,
                     ImageFormat.Bmp, ImageFormat.Ico, ImageFormat.Qoi, ImageFormat.Pnm })
        {
            var label = $"stream {format}";
            var file = ImageCodecs.Encode(rgb, w, h, PixelFormat.Rgb24, format);
            using var sink = new MemoryStream();
            await using (var session = ImageCodecs.CreateEncoder(format, sink, leaveOpen: true))
            {
                var frame = session.AddFrame(w, h, PixelFormat.Rgb24);
                for (var y = 0; y < h; y += 4)
                    await frame.WriteRowsAsync(rgb.AsMemory(y * w * 3), Math.Min(4, h - y));
                await session.CommitAsync();
                hashes.Add($"{format}={(session.IsStreaming ? 's' : 'b')}");
            }
            Check(sink.ToArray().AsSpan().SequenceEqual(file), label, "CreateEncoder(Stream)");

            await using var reader = await ImageCodecs.OpenRowReaderAsync(new ForwardStream(file), PixelFormat.Bgra32);
            var rows = new byte[reader.Width * reader.Height * 4];
            while (reader.RowsRead < reader.Height)
                await reader.ReadRowsAsync(rows.AsMemory(reader.RowsRead * reader.Width * 4), 7);
            var expected = new byte[rows.Length];
            Check(ImageCodecs.TryDecodeInto(file, expected, 0, PixelFormat.Bgra32), label, "TryDecodeInto Bgra32");
            Check(rows.AsSpan().SequenceEqual(expected), label, "OpenRowReaderAsync Bgra32");
            hashes[^1] += $"/{Hash(rows)}";
        }
        Check(Throws<InvalidDataException>(() => ImageCodecs.OpenRowReader(new ForwardStream("not an image"u8.ToArray()), PixelFormat.Rgba32)),
            "stream", "OpenRowReader (unknown)");
        Console.WriteLine($"facade streaming\t{string.Join(' ', hashes)}");
        return 1;
    }

    // Every row of data through the synchronous row reader, Rgba32, in bands of 5.
    private static byte[] ReadRows(byte[] data)
    {
        using var reader = ImageCodecs.OpenRowReader(new ForwardStream(data), PixelFormat.Rgba32);
        var rows = new byte[reader.Width * reader.Height * 4];
        while (reader.RowsRead < reader.Height)
            reader.ReadRows(rows.AsSpan(reader.RowsRead * reader.Width * 4), 5);
        return rows;
    }

    /// <summary>A stream that cannot seek and hands out at most 100 bytes per read, as a network stream does.</summary>
    private sealed class ForwardStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, 100), data.Length - _position);
            data.AsSpan(_position, n).CopyTo(buffer.AsSpan(offset));
            _position += n;
            return n;
        }
    }

    private static async Task<List<(string, byte[])>> SamplesAsync()
    {
        const int w = 37, h = 23;
        var rgb = Program.Pattern(w, h);
        var rgba = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            rgb.AsSpan(i * 3, 3).CopyTo(rgba.AsSpan(i * 4));
            rgba[i * 4 + 3] = (byte)(i * 7);
        }

        using var tiff = new MemoryStream();
        await using (var writer = TiffWriter.Create(tiff))
        {
            await writer.AddPageAsync(rgb, w, h);
            await writer.AddPageAsync(rgb.Reverse().ToArray(), w, h);
            await writer.FlushAsync();
        }

        return
        [
            ("png", PngWriter.Encode(rgba, w, h)),
            ("png-quantize", PngWriter.Encode(rgba, w, h, new PngWriteOptions { Quantize = new PngQuantizeOptions { MaxColors = 64, MaxQuality = 80 } })),
            ("png-quantize-fs", PngWriter.Encode(rgba, w, h, new PngWriteOptions { Quantize = new PngQuantizeOptions { Dither = true } })),
            ("png-quantize-large", PngWriter.Encode(Noisy(320, 240), 320, 240, new PngWriteOptions { Quantize = new PngQuantizeOptions { MaxQuality = 20 } })),
            ("png-quantize-large-fs", PngWriter.Encode(Noisy(320, 240), 320, 240, new PngWriteOptions { Quantize = new PngQuantizeOptions { Dither = true } })),
            ("apng", Apng(rgba, w, h, wide: false)),
            ("apng-16", Apng(rgba, w, h, wide: true)),
            ("jpeg", JpegEncoder.Encode(rgb, w, h, 3, new JpegEncodeOptions { Quality = 80 })),
            ("tiff", tiff.ToArray()),
            ("jbig2", Fixture("sym.jb2")),
            ("j2k", Fixture("rgb-struct64.j2k")),
            ("jp2", Fixture("jp2-rgb-struct64.jp2")),
            ("webp-lossy", Fixture("astronaut-192-q20-normal.webp")),
            ("webp-lossless", Fixture("lossless-palette-16.webp")),
            ("webp-anim", Fixture("anim-img2webp-mixed.webp")),
            ("avif", Fixture("screen-testsrc2-1280x720-lr-wiener-sgr.avif")),
            ("avif-alpha", Fixture("container-tiny-3x7.avif")),
            ("webp-enc-lossless", WebpEncoder.EncodeLossless(rgba, w, h, PixelFormat.Rgba32)),
            ("webp-enc-lossy", WebpEncoder.EncodeLossy(rgb, w, h, PixelFormat.Rgb24, new WebpLossyEncodeOptions { Quality = 60, Effort = 6 })),
            ("webp-enc-lossy-alpha", WebpEncoder.EncodeLossy(rgba, w, h, PixelFormat.Rgba32, new WebpLossyEncodeOptions { Quality = 60, Effort = 6 })),
            ("webp-enc-anim", WebpEncoder.EncodeAnimation(
                [new WebpAnimationCanvasFrame(rgba, TimeSpan.FromMilliseconds(50)), new WebpAnimationCanvasFrame(rgba.Reverse().ToArray(), TimeSpan.FromMilliseconds(50))],
                w, h, PixelFormat.Rgba32, new WebpAnimationEncodeOptions { Mode = WebpAnimationMode.Mixed })),
            ("gif", GifEncoder.Encode(rgb, w, h, 3)),
            ("gif-dither", GifEncoder.Encode(rgba, w, h, 4, new GifEncodeOptions { Dither = true })),
            ("gif-anim", GifEncoder.EncodeAnimation(
                [new GifAnimationFrame(rgb, TimeSpan.FromMilliseconds(50)), new GifAnimationFrame(rgb.Reverse().ToArray(), TimeSpan.FromMilliseconds(50))],
                w, h, 3)),
            ("bmp", BmpEncoder.Encode(rgb, w, h, 3)),
            ("bmp-argb", BmpEncoder.Encode(rgba, w, h, 4)),
            ("bmp-rle8", BmpEncoder.Encode(rgb, w, h, 3, new BmpEncodeOptions { Format = BmpEncodeFormat.Indexed8, Rle = true })),
            ("bmp-565", BmpEncoder.Encode(rgb, w, h, 3, new BmpEncodeOptions { Format = BmpEncodeFormat.Rgb565 })),
            ("ico", IcoEncoder.Encode(
                [new IcoFrame(rgba, w, h), new IcoFrame(rgba, w, h, Encoding: IcoImageEncoding.Png), new IcoFrame(rgb, w, h, PixelFormat.Rgb24, IcoImageEncoding.Bmp4)])),
            ("cur", IcoEncoder.EncodeCursor([new IcoFrame(rgba, w, h, HotspotX: 3, HotspotY: 4)])),
            ("qoi", QoiEncoder.Encode(rgba, w, h, PixelFormat.Rgba32)),
            ("qoi-rgb", QoiEncoder.Encode(rgb, w, h, PixelFormat.Rgb24)),
            ("ppm", PnmEncoder.Encode(rgb, w, h, PixelFormat.Rgb24)),
            ("pgm-plain-16", PnmEncoder.Encode(rgb, w, h, PixelFormat.Rgb24, new PnmEncodeOptions { Format = PnmFormat.PlainGraymap, MaxValue = 1000 })),
            ("pbm", PnmEncoder.Encode(rgb, w, h, PixelFormat.Rgb24, new PnmEncodeOptions { Format = PnmFormat.Bitmap })),
            ("pam", PnmEncoder.Encode(rgba, w, h, PixelFormat.Rgba32)),
            ("pfm", PnmEncoder.EncodePfm([.. rgb.Select(v => v / 255f)], w, h, 3)),
        ];
    }

    // An animated PNG of three frames (the second a mirror, the third changing a corner only), through the encoder class.
    // Gradients plus noise, with translucent pixels: tens of thousands of colours, enough for the quantizer's
    // merged-colour path, which the small image never reaches.
    private static byte[] Noisy(int w, int h)
    {
        var rgba = new byte[w * h * 4];
        var s = 12345u;
        for (var i = 0; i < w * h; i++)
        {
            s = s * 1664525 + 1013904223;
            int x = i % w, y = i / w, n = (int)(s >> 26) - 32;
            rgba[i * 4] = (byte)Math.Clamp(x * 255 / w + n, 0, 255);
            rgba[i * 4 + 1] = (byte)Math.Clamp(y * 255 / h - n, 0, 255);
            rgba[i * 4 + 2] = (byte)Math.Clamp((x + y) * 255 / (w + h) + n / 2, 0, 255);
            rgba[i * 4 + 3] = (byte)(x < w / 4 ? 255 * x / (w / 4) : 255);
        }
        return rgba;
    }

    private static byte[] Apng(byte[] rgba, int w, int h, bool wide)
    {
        var encoder = new PngAnimationEncoder(w, h, new PngWriteOptions { LoopCount = 2 }, sixteenBit: wide);
        var third = (byte[])rgba.Clone();
        third[0] ^= 0x55;
        third[4] ^= 0x55;
        foreach (var frame in new[] { rgba, rgba.Reverse().ToArray(), third })
            encoder.AddFrame(frame, PixelFormat.Rgba32, TimeSpan.FromMilliseconds(50));
        return encoder.Encode();
    }
    // The test project's fixtures, embedded by file name (see the .csproj): browser-wasm has no file system.
    private static byte[] Fixture(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"fixture {name} is not embedded");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // Float rasters (PFM) have no 8-bit form: their samples are hashed as they are.
    private static byte[] Pixels(IDecodedImage image) =>
        image.SampleFormat == SampleFormat.Float32 ? [.. System.Runtime.InteropServices.MemoryMarshal.AsBytes(image.ToFloats().AsSpan())] : image.ToRgba8();

    private static bool Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data))[..16];

    private static void Check([DoesNotReturnIf(false)] bool ok, string label, string call)
    {
        if (!ok)
            throw new InvalidOperationException($"facade {label}: {call} failed");
    }
}

/// <summary>A stream that cannot seek: an upload or a pipe.</summary>
internal sealed class ForwardStream(byte[] data) : Stream
{
    private readonly MemoryStream _inner = new(data);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 100));
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}