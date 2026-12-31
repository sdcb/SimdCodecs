using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Avif;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;
using Xunit;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// Our AVIF files read by libavif and its AV1 decoder: it accepts them in strict mode, and every plane of every frame is
/// what our encoder reconstructed. Random codings reach the syntax the search seldom writes, so an error our encoder and
/// decoder share would show here.
/// </summary>
public sealed class AvifEncoderOracleTests
{
    public static TheoryData<int, string> Matrix => AvifEncoderCoreTests.Matrix;

    private static ushort[] Samples(Av1Picture picture, int plane)
    {
        int w = picture.OutputPlaneWidth(plane), h = picture.OutputPlaneHeight(plane), stride = picture.PlaneStrides[plane];
        var result = new ushort[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
                result[y * w + x] = picture.BytePlanes ? picture.PlanesOf<byte>()[plane][y * stride + x] : picture.PlanesOf<ushort>()[plane][y * stride + x];
        }
        return result;
    }

    private static void Check(Av1SequenceConfig config, Av1EncoderSettings settings, int frames)
    {
        var encoder = new Av1FrameEncoder(config, settings);
        var samples = new List<byte[]>();
        var expected = new List<ushort[][]>();
        for (int i = 0; i < frames; i++)
        {
            samples.Add(encoder.Encode(AvifEncoderCoreTests.Source(encoder, settings.RandomSeed ?? 1, i * 3), key: i == 0, TestContext.Current.CancellationToken));
            var r = encoder.Reconstruction!;
            expected.Add([.. Enumerable.Range(0, r.PlaneCount).Select(p => Samples(r, p))]);
        }
        byte[] file = AvifWriter.Write(new AvifStream(config, encoder.SequenceObu(), samples) { Sync = [.. samples.Select((_, i) => i == 0)] }, null,
            new AvifFileInfo { Nclx = (1, 13, 6), Durations = config.Still ? null : [.. samples.Select(_ => 40u)] });

        string context = $"{config.Width}x{config.Height} {config.BitDepth}b {config.SubX}{config.SubY} mono {config.Monochrome} q{settings.QIndex} seed {settings.RandomSeed}";
        var decoded = AvifNativeDecoder.Decode(file);
        decoded.Frames.Count.ShouldBe(frames, context);
        for (int i = 0; i < frames; i++)
        {
            for (int p = 0; p < expected[i].Length; p++)
            {
                int same = decoded.Frames[i].Planes[p].AsSpan().CommonPrefixLength(expected[i][p]);
                if (same != expected[i][p].Length)
                    Assert.Fail($"{context}: frame {i} plane {p} differs from sample {same} of {expected[i][p].Length}.");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Stills(int depth, string format)
    {
        AvifNativeDecoder.RequireOrSkip();
        foreach (int q in (int[])[0, 1, 90, 255])
            Check(AvifEncoderCoreTests.Config(150, 106, depth, format), new() { QIndex = q, Effort = 5 }, 1);
        for (int seed = 0; seed < 16; seed++)
        {
            Check(AvifEncoderCoreTests.Config(97 + seed * 5, 141 - seed * 7, depth, format), new()
            {
                QIndex = seed % 4 == 0 ? 0 : 15 + seed * 15, RandomSeed = seed, ScreenContent = seed % 2 == 1,
                ExtraTileCols = seed % 3 == 2 ? 1 : 0, ExtraTileRows = seed % 5 == 4 ? 1 : 0,
            }, 1);
        }
    }

    /// <summary>A frame wider than 4096 samples must be split into tiles, and one of more than 4096 x 2304 likewise.</summary>
    [Theory]
    [InlineData(4168, 72)]
    [InlineData(72, 5000)]
    public void Frames_beyond_one_tiles_limits(int width, int height)
    {
        AvifNativeDecoder.RequireOrSkip();
        Check(AvifEncoderCoreTests.Config(width, height, 8, "420"), new() { QIndex = 120, Effort = 1 }, 1);
        Check(AvifEncoderCoreTests.Config(width, height, 10, "444", still: false), new() { QIndex = 120, Effort = 1 }, 2);
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Sequences(int depth, string format)
    {
        AvifNativeDecoder.RequireOrSkip();
        Check(AvifEncoderCoreTests.Config(120, 90, depth, format, still: false), new() { QIndex = 80, Effort = 5 }, 4);
        for (int seed = 0; seed < 10; seed++)
        {
            Check(AvifEncoderCoreTests.Config(101 + seed * 9, 75 + seed * 6, depth, format, still: false), new()
            {
                QIndex = seed % 5 == 0 ? 0 : 20 + seed * 23, RandomSeed = seed, ScreenContent = seed % 2 == 1, ExtraTileCols = seed % 3 == 2 ? 1 : 0,
            }, 4);
        }
    }
}
