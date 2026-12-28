using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Jpeg;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// Verifies that the DRI/RST multi-threaded decode paths (both whole-image <see cref="JpegDecoder.DecodeTo"/> and
/// streaming <see cref="ImageCodecs.OpenRowReader"/>) and the scaled AC fast-skip paths produce byte-for-byte
/// identical output to the single-threaded full-AC reference decode across subsampling modes, scales, regions,
/// restart-interval geometries, and corrupted RST streams.
/// </summary>
public sealed class JpegParallelRestartTests
{
    private static byte[] MakePatternRgb(int width, int height)
    {
        byte[] rgb = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                // Mix low-frequency sky on top and high-frequency detail below to exercise variable row sizes.
                if (y < height / 4)
                {
                    rgb[i + 0] = (byte)(20 + (x * 40 / width));
                    rgb[i + 1] = (byte)(80 + (y * 80 / Math.Max(1, height / 4)));
                    rgb[i + 2] = 200;
                }
                else
                {
                    rgb[i + 0] = (byte)((x * 7 + y * 3) ^ ((x >> 3) * 19));
                    rgb[i + 1] = (byte)((x * 5 + y * 11) ^ ((y >> 3) * 23));
                    rgb[i + 2] = (byte)((x * 13 - y * 7) ^ (((x + y) >> 4) * 31));
                }
            }
        }

        return rgb;
    }

    private static byte[] MakePatternGray(int width, int height)
    {
        byte[] gray = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                gray[y * width + x] = (byte)((x * 9 + y * 5) ^ ((x >> 3) * 17) ^ ((y >> 3) * 29));
        }

        return gray;
    }

    /// <summary>
    /// Decodes via <see cref="JpegCore"/> with a no-op <see cref="JpegCore.BlockHook"/>, which bypasses both
    /// the DRI/RST parallel path and the scaled AC fast-skip path, giving the exact serial reference output.
    /// </summary>
    private static byte[] DecodeSerialReference(byte[] jpeg, JpegPixelFormat format, JpegScale scale, (int X, int Y, int Width, int Height)? region = null)
    {
        JpegInfo info = JpegDecoder.ReadInfo(jpeg);
        (int w, int h) = region is { } r
            ? (r.Width, r.Height)
            : info.ScaledSize(scale);
        int bpp = format == JpegPixelFormat.Gray8 ? 1 : 3;
        byte[] dest = new byte[w * h * bpp];
        JpegCore core = new(jpeg, (int)scale)
        {
            BlockHook = static (_, _, _, _) => { },
        };
        try
        {
            core.Begin();
            if (region is { } reg)
                core.SetOutputWindow(reg.X, reg.Y, reg.Width, reg.Height);
            core.DecodeInto(dest, w * bpp, format);
        }
        finally
        {
            core.ReturnBuffers();
        }

        return dest;
    }

    private static void AssertEqualPixels(byte[] actual, byte[] expected, int width, int height, int bpp, string context)
    {
        if (actual.AsSpan().SequenceEqual(expected))
            return;

        for (int i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected[i])
            {
                int row = i / (width * bpp);
                int col = (i % (width * bpp)) / bpp;
                int ch = i % bpp;
                actual[i].ShouldBe(expected[i], $"{context}: first diff at y={row}/{height}, x={col}/{width}, ch={ch}");
            }
        }
    }

    private static byte[] DecodeStreaming(byte[] jpeg, PixelFormat format, int scaleDenominator, int bandRows, int readChunkSize)
    {
        using ChunkedStream stream = new(jpeg, readChunkSize);
        DecodeOptions options = new() { ScaleDenominator = scaleDenominator };
        using IImageRowReader reader = ImageCodecs.OpenRowReader(stream, format, options, leaveOpen: true);
        int stride = reader.Width * format.BytesPerPixel;
        byte[] output = new byte[stride * reader.Height];
        int y = 0;
        while (y < reader.Height)
        {
            int want = Math.Min(bandRows, reader.Height - y);
            int got = reader.ReadRows(output.AsSpan(y * stride, want * stride), want);
            got.ShouldBeGreaterThan(0);
            y += got;
        }

        reader.ReadRows(Span<byte>.Empty, 0).ShouldBe(0);
        return output;
    }

    [Theory]
    [InlineData(JpegSubsampling.Chroma444, 128, 1024, 1024)] // 1 MCU row per interval (49,152 blocks)
    [InlineData(JpegSubsampling.Chroma444, 256, 1024, 1024)] // 2 MCU rows per interval
    [InlineData(JpegSubsampling.Chroma444, 64, 1024, 1024)]  // 2 intervals per MCU row
    [InlineData(JpegSubsampling.Chroma420, 64, 1024, 1024)]  // 4:2:0 vertical resample + 1 MCU row per interval (24,576 blocks)
    [InlineData(JpegSubsampling.Chroma420, 128, 1024, 1024)] // 4:2:0 + 2 MCU rows per interval
    [InlineData(JpegSubsampling.Chroma420, 65, 1031, 1019)]  // 4:2:0 odd non-MCU-aligned dimensions (mcuX = 65)
    public void ParallelRestart_Color_MatchesSerialReferenceAcrossAllScales(
        JpegSubsampling subsampling, int restartInterval, int width, int height)
    {
        byte[] rgb = MakePatternRgb(width, height);
        JpegEncodeOptions encOpt = new()
        {
            Quality = 82,
            Subsampling = subsampling,
            RestartInterval = restartInterval,
        };
        byte[] jpeg = JpegEncoder.Encode(rgb, width, height, 3, encOpt);

        foreach (JpegScale scale in (JpegScale[])[JpegScale.Full, JpegScale.Half, JpegScale.Quarter, JpegScale.Eighth])
        {
            byte[] expected = DecodeSerialReference(jpeg, JpegPixelFormat.Bgr24, scale);

            (int sw, int sh) = JpegDecoder.ReadInfo(jpeg).ScaledSize(scale);
            byte[] actual = new byte[sw * sh * 3];
            JpegDecoder.DecodeTo(jpeg, actual, sw * 3, JpegPixelFormat.Bgr24, scale, TestContext.Current.CancellationToken);
            AssertEqualPixels(actual, expected, sw, sh, 3,
                $"DecodeTo mismatch: {subsampling}, DRI={restartInterval}, {width}x{height}, scale={scale}");

            // Streaming OpenRowReader with both large band (hits parallel batch) and small chunked reads.
            byte[] streamedLarge = DecodeStreaming(jpeg, PixelFormat.Bgr24, (int)scale, bandRows: 256, readChunkSize: 65536);
            streamedLarge.SequenceEqual(expected).ShouldBeTrue(
                $"OpenRowReader(band=256) mismatch: {subsampling}, DRI={restartInterval}, scale={scale}");

            byte[] streamedOdd = DecodeStreaming(jpeg, PixelFormat.Bgr24, (int)scale, bandRows: 37, readChunkSize: 4096);
            streamedOdd.SequenceEqual(expected).ShouldBeTrue(
                $"OpenRowReader(band=37) mismatch: {subsampling}, DRI={restartInterval}, scale={scale}");
        }
    }

    [Fact]
    public void ParallelRestart_Grayscale_MatchesSerialReferenceAcrossAllScales()
    {
        const int width = 1280, height = 1024; // 160x128 = 20,480 blocks (>= ParallelMinBlocks)
        byte[] gray = MakePatternGray(width, height);
        JpegEncodeOptions encOpt = new()
        {
            Quality = 85,
            RestartInterval = width / 8, // 1 MCU row per interval
        };
        byte[] jpeg = JpegEncoder.Encode(gray, width, height, 1, encOpt);

        foreach (JpegScale scale in (JpegScale[])[JpegScale.Full, JpegScale.Half, JpegScale.Quarter, JpegScale.Eighth])
        {
            byte[] expected = DecodeSerialReference(jpeg, JpegPixelFormat.Gray8, scale);

            (int sw, int sh) = JpegDecoder.ReadInfo(jpeg).ScaledSize(scale);
            byte[] actual = new byte[sw * sh];
            JpegDecoder.DecodeTo(jpeg, actual, sw, JpegPixelFormat.Gray8, scale, TestContext.Current.CancellationToken);
            actual.SequenceEqual(expected).ShouldBeTrue($"Grayscale DecodeTo mismatch at scale={scale}");

            byte[] streamed = DecodeStreaming(jpeg, PixelFormat.Gray8, (int)scale, bandRows: 128, readChunkSize: 32768);
            streamed.SequenceEqual(expected).ShouldBeTrue($"Grayscale OpenRowReader mismatch at scale={scale}");
        }
    }

    [Theory]
    [InlineData(JpegSubsampling.Chroma444, 128)]
    [InlineData(JpegSubsampling.Chroma420, 64)]
    public void ParallelRestart_RegionDecode_MatchesSerialReference(JpegSubsampling subsampling, int restartInterval)
    {
        const int width = 1024, height = 1024;
        byte[] rgb = MakePatternRgb(width, height);
        byte[] jpeg = JpegEncoder.Encode(rgb, width, height, 3, new JpegEncodeOptions
        {
            Quality = 80,
            Subsampling = subsampling,
            RestartInterval = restartInterval,
        });

        (int X, int Y, int Width, int Height) region = (137, 211, 613, 549);
        byte[] expected = DecodeSerialReference(jpeg, JpegPixelFormat.Rgb24, JpegScale.Full, region);
        byte[] actual = new byte[region.Width * region.Height * 3];
        JpegDecoder.DecodeRegionTo(jpeg, actual, region.Width * 3, JpegPixelFormat.Rgb24, JpegScale.Full,
            region.X, region.Y, region.Width, region.Height, TestContext.Current.CancellationToken);
        actual.SequenceEqual(expected).ShouldBeTrue($"Region decode mismatch for {subsampling}");
    }

    [Fact]
    public void ParallelRestart_CorruptRstMarker_FallsBackToSerialIdentically()
    {
        const int width = 1024, height = 1024;
        byte[] rgb = MakePatternRgb(width, height);
        byte[] jpeg = JpegEncoder.Encode(rgb, width, height, 3, new JpegEncodeOptions
        {
            Quality = 80,
            Subsampling = JpegSubsampling.Chroma444,
            RestartInterval = 128,
        });

        // Corrupt a middle RST marker (flip RSTn -> wrong RST number) so ScanAllRestartIntervals / ScanRestartPrefix rejects it.
        int corrupted = 0;
        for (int i = jpeg.Length / 2; i < jpeg.Length - 1; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] >= 0xD0 && jpeg[i + 1] <= 0xD7)
            {
                jpeg[i + 1] = (byte)(0xD0 + (((jpeg[i + 1] - 0xD0) + 3) & 7));
                corrupted = i;
                break;
            }
        }

        corrupted.ShouldBeGreaterThan(0);

        byte[] expected = DecodeSerialReference(jpeg, JpegPixelFormat.Bgr24, JpegScale.Eighth);
        (int sw, int sh) = JpegDecoder.ReadInfo(jpeg).ScaledSize(JpegScale.Eighth);
        byte[] actual = new byte[sw * sh * 3];
        JpegDecoder.DecodeTo(jpeg, actual, sw * 3, JpegPixelFormat.Bgr24, JpegScale.Eighth, TestContext.Current.CancellationToken);
        actual.SequenceEqual(expected).ShouldBeTrue();

        byte[] streamed = DecodeStreaming(jpeg, PixelFormat.Bgr24, 8, bandRows: 256, readChunkSize: 32768);
        streamed.SequenceEqual(expected).ShouldBeTrue();
    }

    private sealed class ChunkedStream(byte[] data, int maxChunk) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = Math.Min(Math.Min(buffer.Length, maxChunk), data.Length - _pos);
            if (n <= 0)
                return 0;
            data.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
