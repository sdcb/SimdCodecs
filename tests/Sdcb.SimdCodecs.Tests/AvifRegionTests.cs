using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Abstractions.CodecSupport;
using Sdcb.SimdCodecs.Avif;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// AVIF's native region decode (<see cref="DecodeOptions.Region"/>): the output must be exactly the same rectangle cut
/// out of the whole decode, through irot / imir (the region is in display coordinates), converted to another format
/// on the way, for single images and grids, with and without alpha. A grid decodes only the cells the
/// region needs: those it covers and, for subsampled chroma, those a few pixels around it, whose chroma the pixels
/// at the region's edge interpolate; regions that start or end on a cell edge check that margin.
/// </summary>
public sealed class AvifRegionTests
{
    public static TheoryData<string> Fixtures() =>
    [
        "color-fuji-1280x720-icc-exif-xmp-thmb.avif",
        "container-grid-1500x990-3x2-crop.avif",
        "container-grid-alpha-1024x768-prem.avif",
        "perf-photo-almsee-4096x3072-grid-10b.avif",
    ];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Region_is_the_crop_of_the_whole_decode(string fixture)
    {
        byte[] data = AvifTests.ReadFixture(fixture);
        var rng = new Random(fixture.Length * 104729);
        var ct = TestContext.Current.CancellationToken;
        int iterations = fixture.StartsWith("perf-", StringComparison.Ordinal) ? 1 : 2;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            var container = AvifContainer.Parse(data);
            AvifDecoder.EnsureCanvasDimensions(data, container);
            container.Transforms.Clear();
            int w = container.Primary.CanvasWidth, h = container.Primary.CanvasHeight;
            var cell = container.Primary.Tiles.Count > 1 ? container.TileSize(data, container.Primary) : null;
            var regions = new List<PixelRect>();
            if (iteration == 0 && cell is { } t)
            {
                // Cell edges: starting on one, ending on one, one pixel either side, and a single pixel at a corner.
                regions.Add(new PixelRect(t.Width, t.Height, Math.Min(40, w - t.Width), Math.Min(30, h - t.Height)));
                regions.Add(new PixelRect(t.Width - 40, t.Height - 30, 40, 30));
                regions.Add(new PixelRect(t.Width - 1, t.Height - 1, 2, 2));
                regions.Add(new PixelRect(t.Width + 1, 0, 1, 1));
                regions.Add(new PixelRect(t.Width - 1, t.Height, 1, 1));
            }
            else if (iteration > 0)
            {
                int turns = rng.Next(0, 4);
                if (turns != 0)
                {
                    container.Transforms.Add(new AvifContainer.Transform(AvifContainer.PropIrot, turns, 0, null));
                    if ((turns & 1) != 0) (w, h) = (h, w);
                }
                if (rng.Next(2) == 0)
                    container.Transforms.Add(new AvifContainer.Transform(AvifContainer.PropImir, rng.Next(2), 0, null));
            }
            regions.Add(new PixelRect(rng.Next(0, w / 2), rng.Next(0, h / 2), rng.Next(1, w / 2), rng.Next(1, h / 2)));
            regions.Add(new PixelRect(rng.Next(0, w - 40), rng.Next(0, h - 30), 37, 29));

            foreach (var output in new[] { AvifRgbOutput.Rgba8, AvifRgbOutput.Rgba16 })
            {
                int bpp = output == AvifRgbOutput.Rgba16 ? 8 : 4;
                var source = output == AvifRgbOutput.Rgba16 ? PixelFormat.Rgba64 : PixelFormat.Rgba32;
                var whole = new byte[w * h * bpp];
                AvifDecoder.DecodeContainerRgba(data, container, output, whole, w * bpp, null, null, ct);
                foreach (var region in regions)
                {
                    foreach (var format in new[] { source, PixelFormat.Bgr24 })
                    {
                        if (format != source && container.Transforms.Count > 0)
                            continue; // rows are converted on the way only where the placement keeps them
                        int fb = format.BytesPerPixel;
                        int stride = region.Width * fb + 5;
                        var part = new byte[stride * region.Height];
                        part.AsSpan().Fill(0xA5);
                        AvifDecoder.DecodeContainerRgba(data, container, output, part, stride, region, format == source ? null : format, ct);
                        var expected = new byte[stride * region.Height];
                        expected.AsSpan().Fill(0xA5);
                        PixelConverter.Convert(whole.AsSpan((region.Y * w + region.X) * bpp), w * bpp, source, expected, stride, format,
                            region.Width, region.Height);
                        if (!part.AsSpan().SequenceEqual(expected))
                        {
                            int row = Enumerable.Range(0, region.Height).First(y => !part.AsSpan(y * stride, stride).SequenceEqual(expected.AsSpan(y * stride, stride)));
                            Assert.Fail($"{fixture} iteration {iteration} {output} -> {format} region {region}: row {row} differs.");
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void Facade_region_and_scale_equal_the_crop_of_the_whole_decode_and_reject_one_outside()
    {
        byte[] data = AvifTests.ReadFixture("container-grid-1500x990-3x2-crop.avif");
        var ct = TestContext.Current.CancellationToken;
        using var whole = AvifImageDecoder.Decode(data, cancellationToken: ct);
        var region = new PixelRect(401, 457, 300, 200);
        using (var part = AvifImageDecoder.Decode(data, new DecodeOptions { Region = region }, ct))
        {
            (part.Width, part.Height).ShouldBe((300, 200));
            using var crop = RasterImage.Crop(whole, region);
            part.Pixels.ToArray().ShouldBe(crop.Pixels.ToArray());

            const int Stride = 300 * 4 + 7;
            var into = new byte[Stride * 200];
            AvifImageDecoder.TryDecodeInto(data, into, Stride, PixelFormat.Bgra32, new DecodeOptions { Region = region }, ct).ShouldBeTrue();
            var expected = new byte[into.Length];
            crop.TryCopyTo(expected, Stride, PixelFormat.Bgra32).ShouldBeTrue();
            into.ShouldBe(expected);
        }

        // A scale with a region: the box filter of the whole image, cut.
        var scaledRegion = new PixelRect(51, 33, 120, 90);
        var scaledOptions = new DecodeOptions { ScaleDenominator = 4, Region = scaledRegion };
        using (var scaled = AvifImageDecoder.Decode(data, scaledOptions, ct))
        using (var reference = DecodeOptions.Apply(RasterImage.Crop(whole, new PixelRect(0, 0, whole.Width, whole.Height)), scaledOptions))
        {
            (scaled.Width, scaled.Height).ShouldBe((reference.Width, reference.Height));
            scaled.Pixels.ToArray().ShouldBe(reference.Pixels.ToArray());
        }

        Should.Throw<ArgumentException>(() =>
            AvifImageDecoder.Decode(data, new DecodeOptions { Region = new PixelRect(whole.Width - 10, 0, 100, 10) }, ct));
    }
}
