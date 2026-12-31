using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Avif.Av1;
using Shouldly;
using Xunit;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The AV1 encoder against the AV1 decoder, below the container: what the encoder believes it reconstructed is what the
/// decoder decodes, sample for sample, over every bit depth and chroma format, with the search's own choices and with
/// random ones (which reach the syntax the search seldom picks). A lossless frame decodes to its source.
/// </summary>
public sealed class AvifEncoderCoreTests
{
    [Fact]
    public void Symbols_decode_to_what_was_encoded()
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            ushort[][] Tables() => [.. Enumerable.Range(2, 15).Select(n => (ushort[])[.. Enumerable.Range(1, n).Select(i => (ushort)(32768 * i / n)), 0])];
            ushort[][] write = Tables(), read = Tables();
            var encoder = new Av1SymbolEncoder(disableCdfUpdate: seed % 5 == 4);
            var symbols = new List<(int Table, int Value)>();
            for (int i = 0; i < seed * 37; i++)
            {
                int table = random.Next(-2, write.Length);
                int value = table == -2 ? random.Next(1, 70000) : table == -1 ? random.Next(2) : random.Next(3) == 0 ? random.Next(table + 2) : seed % 2 * (table + 1);
                symbols.Add((table, value));
                if (table == -2) encoder.Golomb(value);
                else if (table == -1) encoder.Bool(value);
                else encoder.Symbol(write[table], value);
            }
            var decoder = new Av1SymbolDecoder(encoder.Finish(), disableCdfUpdate: seed % 5 == 4);
            for (int i = 0; i < symbols.Count; i++)
            {
                var (table, value) = symbols[i];
                int actual = table == -2 ? decoder.ReadGolomb() : table == -1 ? decoder.ReadBool() : decoder.ReadSymbol(read[table]);
                if (actual != value) Assert.Fail($"seed {seed} symbol {i} of table {table}: {actual}, not {value}");
            }
            decoder.Exit();
        }
    }

    public static TheoryData<int, string> Matrix
    {
        get
        {
            var data = new TheoryData<int, string>();
            foreach (int depth in (int[])[8, 10, 12])
            {
                foreach (string format in (string[])["400", "420", "422", "444"])
                    data.Add(depth, format);
            }
            return data;
        }
    }

    internal static Av1SequenceConfig Config(int width, int height, int depth, string format, bool still = true) => new()
    {
        Width = width, Height = height, BitDepth = depth, Monochrome = format == "400",
        SubX = format == "444" ? 0 : 1, SubY = format is "420" or "400" ? 1 : 0, Still = still,
        ColorPrimaries = 1, TransferCharacteristics = 13, MatrixCoefficients = 6,
    };

    /// <summary>Gradients, noise, edges and flat-coloured glyph-like detail, moving with <paramref name="shift"/>.</summary>
    internal static Av1Picture Source(Av1FrameEncoder encoder, int seed, int shift = 0)
    {
        var picture = encoder.NewSource();
        int max = (1 << picture.BitDepth) - 1;
        for (int p = 0; p < picture.PlaneCount; p++)
        {
            int w = picture.OutputPlaneWidth(p), h = picture.OutputPlaneHeight(p);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int u = x + shift;
                    var noise = (uint)((u * 73856093) ^ (y * 19349663) ^ ((seed + p) * 83492791));
                    noise = (noise ^ (noise >> 13)) * 1274126177u;
                    double v = ((u >> 5) + (y >> 5)) % 4 switch
                    {
                        0 => 0.2 + 0.6 * ((u + 2 * y) % 97) / 97,
                        1 => 0.5 + 0.3 * Math.Sin(u * 0.21 + p) * Math.Cos(y * 0.13) + (noise >> 24) / 2048.0,
                        2 => ((u >> 2) ^ (y >> 3)) % 3 == 0 ? 0.9 : 0.1,
                        _ => 0.4 + p * 0.1,
                    };
                    int value = Math.Clamp((int)(v * max), 0, max);
                    int at = y * picture.PlaneStrides[p] + x;
                    if (picture.BytePlanes) picture.PlanesOf<byte>()[p][at] = (byte)value;
                    else picture.PlanesOf<ushort>()[p][at] = (ushort)value;
                }
            }
        }
        Av1FrameEncoder.ExtendEdges(picture);
        return picture;
    }

    internal static void ShouldEqual(Av1Picture actual, Av1Picture expected, string context)
    {
        actual.PlaneCount.ShouldBe(expected.PlaneCount, context);
        for (int p = 0; p < expected.PlaneCount; p++)
        {
            int w = expected.OutputPlaneWidth(p), h = expected.OutputPlaneHeight(p);
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> a = Row(actual, p, y, w), e = Row(expected, p, y, w);
                if (!a.SequenceEqual(e))
                    Assert.Fail($"{context}: plane {p} row {y} differs from byte {a.CommonPrefixLength(e)} of {w} samples.");
            }
        }
    }

    private static ReadOnlySpan<byte> Row(Av1Picture picture, int p, int y, int w) => picture.BytePlanes
        ? picture.PlanesOf<byte>()[p].AsSpan(y * picture.PlaneStrides[p], w)
        : MemoryMarshal.AsBytes(picture.PlanesOf<ushort>()[p].AsSpan(y * picture.PlaneStrides[p], w));

    private static void RoundTrip(Av1SequenceConfig config, Av1EncoderSettings settings, int frames = 1)
    {
        var encoder = new Av1FrameEncoder(config, settings);
        var session = new Av1DecoderSession();
        for (int i = 0; i < frames; i++)
        {
            var source = Source(encoder, settings.RandomSeed ?? 1, i * 3);
            byte[] unit = encoder.Encode(source, key: i == 0, TestContext.Current.CancellationToken);
            string context = $"{config.Width}x{config.Height} {config.BitDepth}b sub {config.SubX}{config.SubY} mono {config.Monochrome} q{settings.QIndex} effort {settings.Effort} seed {settings.RandomSeed} frame {i}";
            var decoded = session.DecodeTemporalUnit(unit);
            ShouldEqual(decoded, encoder.Reconstruction!, context);
            if (settings.QIndex == 0)
                ShouldEqual(decoded, source, context + " lossless");
        }
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Reconstruction_equals_the_decoders_output(int depth, string format)
    {
        foreach (int q in (int[])[0, 1, 60, 140, 255])
            RoundTrip(Config(150, 106, depth, format), new() { QIndex = q, Effort = 5 });
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Random_codings_decode_to_the_reconstruction(int depth, string format)
    {
        for (int seed = 0; seed < 12; seed++)
        {
            RoundTrip(Config(97 + seed * 5, 141 - seed * 7, depth, format), new()
            {
                QIndex = seed % 4 == 0 ? 0 : 20 + seed * 19, RandomSeed = seed, ScreenContent = seed % 2 == 1,
                ExtraTileCols = seed % 3 == 2 ? 1 : 0, ExtraTileRows = seed % 5 == 4 ? 1 : 0,
            });
        }
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public void Inter_frames_decode_to_the_reconstruction(int depth, string format)
    {
        RoundTrip(Config(120, 90, depth, format, still: false), new() { QIndex = 80, Effort = 5 }, frames: 4);
        RoundTrip(Config(88, 72, depth, format, still: false), new() { QIndex = 0, Effort = 3 }, frames: 3);
        for (int seed = 0; seed < 6; seed++)
        {
            RoundTrip(Config(101 + seed * 9, 75 + seed * 6, depth, format, still: false), new()
            {
                QIndex = seed == 5 ? 0 : 30 + seed * 40, RandomSeed = seed, ScreenContent = seed % 2 == 1, ExtraTileCols = seed % 3 == 2 ? 1 : 0,
            }, frames: 4);
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 7)]
    [InlineData(8, 8)]
    [InlineData(65, 9)]
    [InlineData(17, 130)]
    public void Small_and_odd_sizes(int width, int height)
    {
        foreach (string format in (string[])["400", "420", "422", "444"])
        {
            for (int effort = 0; effort < 10; effort += 3)
            {
                RoundTrip(Config(width, height, 8, format), new() { QIndex = 100, Effort = effort });
                RoundTrip(Config(width, height, 10, format), new() { QIndex = 0, Effort = effort });
            }
        }
    }
}
