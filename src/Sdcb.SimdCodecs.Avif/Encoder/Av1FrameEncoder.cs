using System.Runtime.InteropServices;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>What the frames of a sequence are encoded with.</summary>
internal sealed record Av1EncoderSettings
{
    /// <summary>base_q_idx, 0 .. 255; 0 is lossless.</summary>
    internal int QIndex { get; init; } = 100;
    internal int Effort { get; init; } = 4;
    internal int MaxDegreeOfParallelism { get; init; } = -1;
    /// <summary>For the tests: a seed that makes the blocks' codings random (see <see cref="Av1TileDecoder.Encoder"/>).</summary>
    internal int? RandomSeed { get; init; }
    /// <summary>For the tests: extra tile splits as log2.</summary>
    internal int ExtraTileCols { get; init; }
    internal int ExtraTileRows { get; init; }
    internal bool? ScreenContent { get; init; }
    internal double LambdaScale { get; init; } = 1;
    internal Av1Search? Search { get; init; }
    internal bool VerifySearch { get; init; }
}

/// <summary>
/// Encodes the frames of one AV1 sequence: a key frame, and inter frames that predict from the frame before. The
/// reconstruction it keeps as the reference is made by the decoder's own code from the decoder's own view of the headers.
/// </summary>
internal sealed class Av1FrameEncoder
{
    private readonly Av1SequenceConfig _config;
    private readonly Av1EncoderSettings _settings;
    private readonly byte[] _sequencePayload;
    private readonly Av1DecoderSession _session = new();

    internal Av1SequenceConfig Config => _config;

    internal Av1SequenceHeader Sequence { get; }

    /// <summary>The last frame as a decoder reconstructs it.</summary>
    internal Av1Picture? Reconstruction { get; private set; }

    internal Av1FrameEncoder(Av1SequenceConfig config, Av1EncoderSettings settings)
    {
        _config = config;
        _settings = settings;
        _sequencePayload = Av1HeaderWriter.Sequence(config);
        Sequence = Av1SequenceHeader.Parse(_sequencePayload);
        _session.SequenceHeader = Sequence;
    }

    /// <summary>The sequence header OBU, for <c>av1C</c>.</summary>
    internal byte[] SequenceObu()
    {
        var obu = new List<byte>();
        Av1BitWriter.WriteObu(obu, Av1Constants.ObuSequenceHeader, _sequencePayload);
        return [.. obu];
    }

    private Av1FrameHeader ParseHeader(byte[] header)
    {
        var br = new Av1BitReader(header);
        return Av1FrameHeader.Parse(ref br, Sequence, _session);
    }

    /// <summary>A picture laid out as the frames this encoder reconstructs, for the source samples.</summary>
    internal Av1Picture NewSource()
    {
        // In a session of its own: parsing a key frame's header invalidates the references.
        var br = new Av1BitReader(Av1HeaderWriter.Frame(_config, new Av1FrameConfig { BaseQIdx = 1 }));
        return new(Sequence, Av1FrameHeader.Parse(ref br, Sequence, new Av1DecoderSession()), pooled: false);
    }

    /// <summary>Repeats the last column and row of each plane over the padding, which blocks at the edges cover.</summary>
    internal static void ExtendEdges(Av1Picture picture)
    {
        for (int p = 0; p < picture.PlaneCount; p++)
        {
            if (picture.BytePlanes) Extend(picture.PlanesOf<byte>()[p], picture, p);
            else Extend(picture.PlanesOf<ushort>()[p], picture, p);
        }

        static void Extend<T>(T[] plane, Av1Picture picture, int p) where T : unmanaged
        {
            int w = picture.OutputPlaneWidth(p), h = picture.OutputPlaneHeight(p), stride = picture.PlaneStrides[p];
            for (int y = 0; y < h; y++)
                plane.AsSpan(y * stride + w, stride - w).Fill(plane[y * stride + w - 1]);
            for (int y = h; y < picture.PlaneHeights[p]; y++)
                plane.AsSpan((h - 1) * stride, stride).CopyTo(plane.AsSpan(y * stride));
        }
    }

    /// <summary>
    /// Encodes one frame (its edges extended, see <see cref="ExtendEdges"/>) and returns its temporal unit, with the
    /// sequence header before a key frame and no temporal delimiter, as files store it.
    /// </summary>
    internal byte[] Encode(Av1Picture source, bool key, CancellationToken cancellationToken = default)
    {
        bool lossless = _settings.QIndex == 0;
        var frame = new Av1FrameConfig
        {
            Key = key,
            BaseQIdx = _settings.QIndex,
            ScreenContent = _settings.ScreenContent ?? IsScreenContent(source),
            ExtraTileColsLog2 = _settings.ExtraTileCols + (_settings.RandomSeed is null ? ExtraTiles(source.Width) : 0),
            ExtraTileRowsLog2 = _settings.ExtraTileRows + (_settings.RandomSeed is null ? ExtraTiles(source.Height) : 0),
            CdefBits = 3,
            CdefY = new int[8],
            CdefUv = new int[8],
        };

        var fh = ParseHeader(Av1HeaderWriter.Frame(_config, frame));
        var recon = new Av1Picture(Sequence, fh, pooled: false);
        var state = new Av1FrameState(Sequence, fh);
        var search = _settings.Search ?? Av1Search.ForEffort(_settings.Effort);
        double step = Av1Transform.GetAcQuant(fh, Sequence.BitDepth, 0, 0, fh.BaseQIdx) / 8.0;
        double lambda = Lambda(step, key) * _settings.LambdaScale;

        int tiles = fh.TileCols * fh.TileRows;
        var encoders = new Av1TileDecoder.Encoder[tiles];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = _settings.MaxDegreeOfParallelism, CancellationToken = cancellationToken };
        For(tiles, parallel, t =>
        {
            var decoder = new Av1TileDecoder(Sequence, fh, recon, state, _session);
            var random = _settings.RandomSeed is int seed ? new Random(seed * 31 + t) : null;
            encoders[t] = new Av1TileDecoder.Encoder(decoder, Av1EncoderPixels.Create(source, recon), search, lambda, random) { VerifySearch = _settings.VerifySearch };
            encoders[t].EncodeTile(t / fh.TileCols, t % fh.TileCols, cancellationToken);
            decoder.ReturnScratch();
        });

        if (!lossless)
        {
            frame = Av1PostFilterSearch.Choose(_config, frame, Sequence, ParseHeader, source, recon, state, encoders, _settings);
            fh = ParseHeader(Av1HeaderWriter.Frame(_config, frame));
        }

        var payloads = new byte[tiles][];
        For(tiles, parallel, t => payloads[t] = encoders[t].Symbols.Finish());

        // The frame as the decoder leaves it, kept as the next frame's reference.
        if (!lossless)
            Av1FrameDecoder.RunPostFiltersBeforeGrain(Sequence, fh, recon, state, pooledOutput: false);
        if (!_config.Still)
            _session.UpdateReferenceFrames(Sequence, fh, recon, state, encoders[0].Cdfs);
        Reconstruction = recon;

        var parts = new List<byte[]> { Av1HeaderWriter.Frame(_config, frame) };
        if (tiles > 1)
            parts.Add([0]); // tile_start_and_end_present_flag and alignment
        for (int t = 0; t < tiles; t++)
        {
            if (t < tiles - 1)
            {
                var size = new byte[Av1HeaderWriter.TileSizeBytes];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(size, payloads[t].Length - 1);
                parts.Add(size);
            }
            parts.Add(payloads[t]);
        }
        var output = new List<byte>();
        if (key)
            Av1BitWriter.WriteObu(output, Av1Constants.ObuSequenceHeader, _sequencePayload);
        Av1BitWriter.WriteObu(output, Av1Constants.ObuFrame, CollectionsMarshal.AsSpan(parts));
        return [.. output];
    }

    private static void For(int count, ParallelOptions options, Action<int> body)
    {
        if (count == 1)
        {
            body(0);
            return;
        }
        try
        {
            Parallel.For(0, count, options, body);
        }
        catch (AggregateException e) when (e.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
        }
    }

    /// <summary>
    /// The squared error worth one bit at a quantizer step (of an orthonormal transform). High-rate theory gives
    /// ln(2) / 6 of the step squared; the factor is tuned by BD-rate.
    /// </summary>
    private static double Lambda(double step, bool key) => (key ? 0.13 : 0.16) * step * step;

    /// <summary>
    /// Splits a side beyond what AV1 requires, as log2: tiles of at least 512 samples a side, so that they can be coded in
    /// parallel. It depends on the size alone, so the bytes do not depend on the machine.
    /// </summary>
    private static int ExtraTiles(int side)
    {
        int log = 0;
        while (side >> (log + 1) >= 512 && log < 3)
            log++;
        // The syntax counts from the fewest tiles the size allows.
        int required = 0;
        while (4096 << required < side)
            required++;
        return Math.Max(0, log - required);
    }

    /// <summary>
    /// Whether enough of the picture is flat-coloured detail (text, line art, charts) for palettes to pay: 16x16 blocks of
    /// two to eight luma values.
    /// </summary>
    private static bool IsScreenContent(Av1Picture source)
    {
        int few = 0, total = 0;
        Span<int> seen = stackalloc int[8];
        for (int y = 0; y + 16 <= source.Height; y += 32)
        {
            for (int x = 0; x + 16 <= source.Width; x += 32)
            {
                int n = 0;
                for (int i = 0; i < 256 && n <= 8; i++)
                {
                    int at = (y + (i >> 4)) * source.PlaneStrides[0] + x + (i & 15);
                    int v = source.BytePlanes ? source.PlanesOf<byte>()[0][at] : source.PlanesOf<ushort>()[0][at];
                    if (seen[..Math.Min(n, 8)].Contains(v)) continue;
                    if (n < 8) seen[n] = v;
                    n++;
                }
                total++;
                if (n is >= 2 and <= 8) few++;
            }
        }
        return few * 12 > total;
    }
}
