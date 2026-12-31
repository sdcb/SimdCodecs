using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif.Av1;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>How an encoded AVIF stores colour difference samples.</summary>
public enum AvifSubsampling : byte
{
    /// <summary>4:2:0 for a lossy picture, 4:4:4 for a lossless one, 4:0:0 for grey pixels.</summary>
    Auto = 0,

    /// <summary>4:2:0: one pair of colour samples for each 2 × 2 pixels.</summary>
    Yuv420,

    /// <summary>4:2:2: one pair for each two pixels of a row.</summary>
    Yuv422,

    /// <summary>4:4:4: one pair for each pixel.</summary>
    Yuv444,

    /// <summary>4:0:0: luma alone; the colour of the pixels is dropped.</summary>
    Yuv400,
}

/// <summary>The content light level an HDR picture declares (<c>clli</c>), in cd/m².</summary>
/// <param name="MaxContentLightLevel">MaxCLL: the brightest pixel.</param>
/// <param name="MaxPictureAverageLightLevel">MaxPALL: the brightest frame average.</param>
public readonly record struct AvifContentLight(ushort MaxContentLightLevel, ushort MaxPictureAverageLightLevel);

/// <summary>Options for <see cref="AvifEncoder"/>, for still pictures and animations.</summary>
public sealed record AvifEncodeOptions : EncodeOptions
{
    /// <summary>
    /// Lossy quality, 0 (smallest) to 100 (best). The scale runs close to libavif's, and so does the default: about the
    /// fidelity of a JPEG of quality 80 to 85. Ignored when <see cref="Lossless"/>.
    /// </summary>
    public int Quality { get; init; } = 60;

    /// <summary>
    /// Code every sample exactly. RGB pixels are stored as GBR 4:4:4 (grey ones as 4:0:0); 16-bit input is exact to the
    /// 12 bits AV1 can hold. Combining it with a subsampled <see cref="Subsampling"/> is an error for RGB pixels.
    /// </summary>
    public bool Lossless { get; init; }

    /// <summary>Compression effort, 0 (fastest, largest) to 9 (slowest, smallest).</summary>
    public int Effort { get; init; } = 4;

    /// <summary>The chroma format.</summary>
    public AvifSubsampling Subsampling { get; init; }

    /// <summary>Bits per sample: 8, 10 or 12, or 0 for 8 with 8-bit pixels and, with 16-bit ones, 10 lossy and 12 lossless.</summary>
    public int BitDepth { get; init; }

    /// <summary>Quality of the alpha plane, 0 to 100; 100 (the default) codes it losslessly.</summary>
    public int AlphaQuality { get; init; } = 100;

    /// <summary>Store colour premultiplied by alpha (the <c>prem</c> reference) instead of straight.</summary>
    public bool PremultiplyAlpha { get; init; }

    /// <summary>
    /// How the pixels are to be turned for display; null takes it from <see cref="Exif"/>. A still picture records it as
    /// <c>irot</c> / <c>imir</c>, an animation's frames are turned; either way the Exif block written says 1.
    /// </summary>
    public ImageOrientation? Orientation { get; init; }

    /// <summary>What the samples' colour means (primaries and transfer, PQ and HLG included); null for sRGB, or for what <see cref="IccProfile"/> says.</summary>
    public ColorEncoding? Color { get; init; }

    /// <summary>The content light level to declare, or null.</summary>
    public AvifContentLight? ContentLight { get; init; }

    /// <summary>How many times an animation plays; 0 for ever.</summary>
    public int LoopCount { get; init; }

    /// <summary>The most frames from one key frame of an animation to the next (seeking starts at one); 0 for only the first.</summary>
    public int MaxKeyframeDistance { get; init; } = 60;

    /// <summary>An ICC profile to embed, or null.</summary>
    public byte[]? IccProfile { get; init; }

    /// <summary>Exif metadata to embed (the TIFF-structured payload), or null.</summary>
    public byte[]? Exif { get; init; }

    /// <summary>XMP metadata to embed, or null.</summary>
    public byte[]? Xmp { get; init; }

    /// <summary>Threads to encode with at most; 0 for as many as there are processors. The output does not depend on it.</summary>
    public int MaxDegreeOfParallelism { get; init; }

    internal double LambdaScale { get; init; } = 1;
    internal int? QIndex { get; init; }
    /// <summary>For the benchmark's tuning: replaces the search that <see cref="Effort"/> names.</summary>
    internal Av1Search? Search { get; init; }
    internal bool VerifySearch { get; init; }

    internal void Validate()
    {
        Check(Quality, 0, 100, nameof(Quality));
        Check(AlphaQuality, 0, 100, nameof(AlphaQuality));
        Check(Effort, 0, 9, nameof(Effort));
        Check(LoopCount, 0, int.MaxValue, nameof(LoopCount));
        Check(MaxKeyframeDistance, 0, int.MaxValue, nameof(MaxKeyframeDistance));
        Check(MaxDegreeOfParallelism, 0, int.MaxValue, nameof(MaxDegreeOfParallelism));
        if (BitDepth is not (0 or 8 or 10 or 12))
            throw new ArgumentOutOfRangeException(nameof(BitDepth), BitDepth, "BitDepth must be 0, 8, 10 or 12.");
        if (!Enum.IsDefined(Subsampling))
            throw new ArgumentOutOfRangeException(nameof(Subsampling), Subsampling, "Unknown chroma format.");
        if (Orientation is { } o && !Enum.IsDefined(o))
            throw new ArgumentOutOfRangeException(nameof(Orientation), o, "Unknown orientation.");

        static void Check(int value, int min, int max, string name)
        {
            if (value < min || value > max)
                throw new ArgumentOutOfRangeException(name, value, $"{name} must be {(max == int.MaxValue ? $"at least {min}" : $"{min}..{max}")}.");
        }
    }
}

/// <summary>One frame of an animation for <see cref="AvifEncoder.EncodeAnimation"/>: tightly packed pixels and how long they show.</summary>
/// <param name="Pixels">The whole canvas, top row first, tightly packed.</param>
/// <param name="Duration">How long the frame shows.</param>
public readonly record struct AvifAnimationFrame(ReadOnlyMemory<byte> Pixels, TimeSpan Duration);

/// <summary>
/// Pure-managed AVIF encoder: AV1 still pictures and image sequences, 8, 10 and 12 bits, every chroma format, lossy and
/// lossless, with alpha and metadata. Built from the AV1, AVIF and ISOBMFF specifications alone.
/// </summary>
public static class AvifEncoder
{
    /// <summary>The largest width or height the encoder takes; a picture also holds at most 2^28 pixels.</summary>
    public const int MaximumDimension = AvifContainer.MaxDimension;

    /// <summary>Encodes a still picture.</summary>
    /// <param name="pixels">The image, top row first.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="format">The pixels' layout: any <see cref="PixelFormat"/>.</param>
    /// <param name="options">The coding; null for the defaults.</param>
    /// <param name="stride">Bytes from one row to the next; 0 means tightly packed.</param>
    /// <param name="cancellationToken">Stops the encode.</param>
    /// <exception cref="ArgumentException">The size, the buffer or an option does not fit.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static byte[] Encode(ReadOnlySpan<byte> pixels, int width, int height, PixelFormat format,
        AvifEncodeOptions? options = null, int stride = 0, CancellationToken cancellationToken = default)
    {
        options ??= new AvifEncodeOptions();
        options.Validate();
        int rowStride = CheckPixels(pixels.Length, width, height, format, stride);
        bool hasAlpha = format.HasAlpha && !AvifYuv.IsOpaque(pixels, width, height, rowStride, format);
        var info = FileInfo(options, hasAlpha);
        var plan = Plan(options, width, height, format, hasAlpha, still: true);
        var source = plan.Color.NewSource();
        var alphaSource = plan.Alpha?.NewSource();
        AvifYuv.Fill(pixels, rowStride, format, source, alphaSource, info.Premultiplied);
        return Still(plan, source, alphaSource, info, cancellationToken);
    }

    /// <summary><see cref="Encode(ReadOnlySpan{byte}, int, int, PixelFormat, AvifEncodeOptions?, int, CancellationToken)"/> writing the file to <paramref name="output"/>.</summary>
    /// <inheritdoc cref="Encode(ReadOnlySpan{byte}, int, int, PixelFormat, AvifEncodeOptions?, int, CancellationToken)"/>
    public static void Encode(ReadOnlySpan<byte> pixels, int width, int height, PixelFormat format, Stream output,
        AvifEncodeOptions? options = null, int stride = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Write(Encode(pixels, width, height, format, options, stride, cancellationToken));
    }

    /// <summary>
    /// Encodes YCbCr planes as they are, without a colour conversion: the counterpart of
    /// <see cref="AvifImageDecoder.TryDecodePlanes"/>. With <see cref="AvifEncodeOptions.Lossless"/> every sample is kept,
    /// in any chroma format.
    /// </summary>
    /// <param name="y">Luma, <paramref name="width"/> × <paramref name="height"/> samples, tightly packed.</param>
    /// <param name="cb">Cb in the size <see cref="AvifEncodeOptions.Subsampling"/> gives, odd sizes rounded up; empty for 4:0:0.</param>
    /// <param name="cr">Cr, likewise.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="bitDepth">Bits per sample: 8, 10 or 12. Samples are right-aligned in their 16 bits.</param>
    /// <param name="matrix">The matrix the planes were made with (full range).</param>
    /// <param name="options">The coding; <see cref="AvifSubsampling.Auto"/> is 4:2:0 here. Its <see cref="AvifEncodeOptions.BitDepth"/> is ignored.</param>
    /// <param name="cancellationToken">Stops the encode.</param>
    /// <exception cref="ArgumentException">The size, a plane, a sample or an option does not fit.</exception>
    public static byte[] EncodePlanes(ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr, int width, int height,
        int bitDepth, MatrixCoefficients matrix, AvifEncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new AvifEncodeOptions();
        options.Validate();
        CheckSize(width, height);
        if (bitDepth is not (8 or 10 or 12))
            throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "The bit depth must be 8, 10 or 12.");
        var subsampling = options.Subsampling == AvifSubsampling.Auto ? AvifSubsampling.Yuv420 : options.Subsampling;
        if (matrix == MatrixCoefficients.Identity && subsampling != AvifSubsampling.Yuv444)
            throw new ArgumentException("The identity matrix (GBR planes) needs 4:4:4.", nameof(matrix));
        var info = FileInfo(options, hasAlpha: false);
        if (info.Nclx is { } nclx)
            info = info with { Nclx = (nclx.Primaries, nclx.Transfer, (int)matrix) };
        var plan = new EncodePlan(new Av1FrameEncoder(Config(options, info, width, height, bitDepth, subsampling, (int)matrix, still: true), Settings(options, alpha: false)), null);
        var source = plan.Color.NewSource();
        for (int p = 0; p < source.PlaneCount; p++)
        {
            var plane = p == 0 ? y : p == 1 ? cb : cr;
            int w = source.OutputPlaneWidth(p), h = source.OutputPlaneHeight(p);
            if (plane.Length < w * h)
                throw new ArgumentException($"Plane {p} needs {w}x{h} samples.");
            if (plane[..(w * h)].ContainsAnyExceptInRange((ushort)0, (ushort)((1 << bitDepth) - 1)))
                throw new ArgumentException($"Plane {p} has a sample above {(1 << bitDepth) - 1}.");
            for (int row = 0; row < h; row++)
            {
                var from = plane.Slice(row * w, w);
                int at = row * source.PlaneStrides[p];
                if (source.BytePlanes)
                {
                    var to = source.PlanesOf<byte>()[p].AsSpan(at, w);
                    for (int x = 0; x < w; x++) to[x] = (byte)from[x];
                }
                else
                {
                    from.CopyTo(source.PlanesOf<ushort>()[p].AsSpan(at));
                }
            }
        }
        Av1FrameEncoder.ExtendEdges(source);
        return Still(plan, source, null, info, cancellationToken);
    }

    /// <summary>
    /// Encodes an animation (an <c>avis</c> image sequence): the first frame and one every
    /// <see cref="AvifEncodeOptions.MaxKeyframeDistance"/> stand alone, the others are predicted from the frame before.
    /// Readers without sequence support show the first frame.
    /// </summary>
    /// <param name="frames">The frames, all of one size and layout.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="format">The layout of every frame.</param>
    /// <param name="options">The coding; null for the defaults.</param>
    /// <param name="cancellationToken">Stops the encode.</param>
    /// <exception cref="ArgumentException">There is no frame, or the size, a buffer, a duration or an option does not fit.</exception>
    public static byte[] EncodeAnimation(IReadOnlyList<AvifAnimationFrame> frames, int width, int height, PixelFormat format,
        AvifEncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        options ??= new AvifEncodeOptions();
        options.Validate();
        if (frames.Count == 0)
            throw new ArgumentException("An animation needs at least one frame.", nameof(frames));
        CheckSize(width, height);
        bool hasAlpha = false;
        foreach (var frame in frames)
        {
            CheckPixels(frame.Pixels.Length, width, height, format, 0);
            hasAlpha |= format.HasAlpha && !hasAlpha && !AvifYuv.IsOpaque(frame.Pixels.Span, width, height, width * format.BytesPerPixel, format);
        }

        // Tracks have no portable rotation, so the pixels are turned.
        var orientation = OrientationOf(options);
        bool turned = orientation != ImageOrientation.Normal;
        int outWidth = turned && (int)orientation >= 5 ? height : width, outHeight = turned && (int)orientation >= 5 ? width : height;
        var info = FileInfo(options, hasAlpha) with { Orientation = ImageOrientation.Normal, LoopCount = options.LoopCount };
        info = WithDurations(info, frames);

        var plan = Plan(options, outWidth, outHeight, format, hasAlpha, still: false);
        var colorSamples = new List<byte[]>(frames.Count);
        var alphaSamples = new List<byte[]>(frames.Count);
        var sync = new bool[frames.Count];
        int stride = outWidth * format.BytesPerPixel;
        byte[]? canvas = turned ? new byte[stride * outHeight] : null;
        for (int i = 0; i < frames.Count; i++)
        {
            var pixels = frames[i].Pixels.Span[..(stride * outHeight)];
            if (canvas is not null)
            {
                PixelTransform.Orient(pixels, width, height, 0, format, orientation, canvas, 0);
                pixels = canvas;
            }
            sync[i] = i == 0 || (options.MaxKeyframeDistance > 0 && i % options.MaxKeyframeDistance == 0);
            var source = plan.Color.NewSource();
            var alphaSource = plan.Alpha?.NewSource();
            AvifYuv.Fill(pixels, stride, format, source, alphaSource, info.Premultiplied);
            colorSamples.Add(plan.Color.Encode(source, sync[i], cancellationToken));
            if (alphaSource is not null)
                alphaSamples.Add(plan.Alpha!.Encode(alphaSource, sync[i], cancellationToken));
        }
        return AvifWriter.Write(
            new AvifStream(plan.Color.Config, plan.Color.SequenceObu(), colorSamples) { Sync = sync },
            plan.Alpha is null ? null : new AvifStream(plan.Alpha.Config, plan.Alpha.SequenceObu(), alphaSamples) { Sync = sync },
            info);
    }

    private static AvifFileInfo WithDurations(AvifFileInfo info, IReadOnlyList<AvifAnimationFrame> frames)
    {
        // Milliseconds when they say every duration exactly, microseconds otherwise.
        bool whole = true;
        foreach (var frame in frames)
        {
            if (frame.Duration < TimeSpan.Zero)
                throw new ArgumentException("A frame's duration is negative.", nameof(frames));
            whole &= frame.Duration.Ticks % TimeSpan.TicksPerMillisecond == 0;
        }
        long unit = whole ? TimeSpan.TicksPerMillisecond : TimeSpan.TicksPerMicrosecond;
        var durations = new uint[frames.Count];
        for (int i = 0; i < durations.Length; i++)
        {
            long d = frames[i].Duration.Ticks / unit;
            if (d > uint.MaxValue)
                throw new ArgumentException($"Frame {i} shows for too long: {frames[i].Duration}.", nameof(frames));
            durations[i] = (uint)d;
        }
        return info with { Durations = durations, Timescale = whole ? 1000u : 1_000_000u };
    }

    private sealed record EncodePlan(Av1FrameEncoder Color, Av1FrameEncoder? Alpha);

    private static byte[] Still(EncodePlan plan, Av1Picture source, Av1Picture? alphaSource, AvifFileInfo info, CancellationToken cancellationToken)
    {
        var color = new AvifStream(plan.Color.Config, plan.Color.SequenceObu(), [plan.Color.Encode(source, key: true, cancellationToken)]) { Sync = [true] };
        var alpha = alphaSource is null ? null
            : new AvifStream(plan.Alpha!.Config, plan.Alpha.SequenceObu(), [plan.Alpha.Encode(alphaSource, key: true, cancellationToken)]) { Sync = [true] };
        return AvifWriter.Write(color, alpha, info);
    }

    private static EncodePlan Plan(AvifEncodeOptions options, int width, int height, PixelFormat format, bool hasAlpha, bool still)
    {
        bool wide = format.BytesPerSample == 2;
        int depth = options.BitDepth != 0 ? options.BitDepth : !wide ? 8 : options.Lossless ? 12 : 10;
        var subsampling = options.Subsampling != AvifSubsampling.Auto ? options.Subsampling
            : format.IsGray ? AvifSubsampling.Yuv400
            : options.Lossless ? AvifSubsampling.Yuv444 : AvifSubsampling.Yuv420;
        if (options.Lossless && !format.IsGray && subsampling != AvifSubsampling.Yuv444)
            throw new ArgumentException("Lossless coding of RGB pixels needs 4:4:4; encode YCbCr planes with EncodePlanes for another chroma format.", nameof(options));
        var info = FileInfo(options, hasAlpha);
        int matrix = MatrixOf(options);
        var color = new Av1FrameEncoder(Config(options, info, width, height, depth, subsampling, matrix, still), Settings(options, alpha: false));
        var alpha = !hasAlpha ? null : new Av1FrameEncoder(new Av1SequenceConfig
        {
            Width = width, Height = height, BitDepth = depth, Monochrome = true, Still = still,
        }, Settings(options, alpha: true));
        return new(color, alpha);
    }

    /// <summary>Identity for lossless, BT.2020 non-constant luminance for BT.2020 primaries, BT.601 otherwise (as JPEG).</summary>
    private static int MatrixOf(AvifEncodeOptions options) =>
        options.Lossless ? 0 : options.Color?.Primaries == ColorPrimaries.BT2020 ? 9 : 6;

    private static Av1SequenceConfig Config(AvifEncodeOptions options, AvifFileInfo info, int width, int height, int depth,
        AvifSubsampling subsampling, int matrix, bool still)
    {
        bool mono = subsampling == AvifSubsampling.Yuv400;
        return new Av1SequenceConfig
        {
            Width = width, Height = height, BitDepth = depth, Monochrome = mono, Still = still,
            SubX = subsampling == AvifSubsampling.Yuv444 ? 0 : 1,
            SubY = subsampling is AvifSubsampling.Yuv420 or AvifSubsampling.Yuv400 ? 1 : 0,
            ColorPrimaries = info.Nclx?.Primaries ?? 2,
            TransferCharacteristics = info.Nclx?.Transfer ?? 2,
            // The identity matrix belongs to 4:4:4 (§6.4.2); a grey picture has no matrix to name.
            MatrixCoefficients = mono && matrix == 0 ? 2 : matrix,
        };
    }

    private static Av1EncoderSettings Settings(AvifEncodeOptions options, bool alpha) => new()
    {
        QIndex = alpha ? (options.AlphaQuality == 100 ? 0 : QIndexOf(options.AlphaQuality))
            : options.Lossless ? 0 : options.QIndex ?? QIndexOf(options.Quality),
        Effort = options.Effort,
        LambdaScale = options.LambdaScale,
        Search = options.Search,
        VerifySearch = options.VerifySearch,
        MaxDegreeOfParallelism = options.MaxDegreeOfParallelism == 0 ? -1 : options.MaxDegreeOfParallelism,
    };

    /// <summary>base_q_idx for a quality: 100 is the finest lossy step, 0 the coarsest.</summary>
    internal static int QIndexOf(int quality) => Math.Clamp((int)Math.Round((100 - quality) * 2.55), 1, 255);

    private static ImageOrientation OrientationOf(AvifEncodeOptions options) =>
        options.Orientation ?? (options.Exif is { Length: > 0 } exif ? ExifOrientation.Read(exif) : ImageOrientation.Normal);

    private static AvifFileInfo FileInfo(AvifEncodeOptions options, bool hasAlpha)
    {
        byte[]? exif = options.Exif is { Length: > 0 } given ? (byte[])given.Clone() : null;
        if (exif is not null)
        {
            if (exif.AsSpan().StartsWith("Exif\0\0"u8))
                exif = exif[6..];
            ExifOrientation.TryReset(exif); // the turn is in the picture's own properties, or done
        }
        // With a profile and no codepoints given, the profile alone says what the colours are.
        (int, int, int)? nclx = options.Color is { } color ? ((int)color.Primaries, (int)color.Transfer, MatrixOf(options))
            : options.IccProfile is { Length: > 0 } ? null : (1, 13, MatrixOf(options));
        return new AvifFileInfo
        {
            Nclx = nclx, Icc = options.IccProfile, Exif = exif, Xmp = options.Xmp, Orientation = OrientationOf(options),
            ContentLight = options.ContentLight, Premultiplied = hasAlpha && options.PremultiplyAlpha,
        };
    }

    private static void CheckSize(int width, int height)
    {
        if (width is < 1 or > MaximumDimension || height is < 1 or > MaximumDimension || (long)width * height > AvifContainer.MaxPixels)
            throw new ArgumentException($"AVIF size {width}x{height} must be 1..{MaximumDimension} on each side and at most {AvifContainer.MaxPixels} pixels.");
    }

    private static int CheckPixels(int length, int width, int height, PixelFormat format, int stride)
    {
        CheckSize(width, height);
        return PixelConverter.TryGetLayout(width, height, format, stride, length, out int rowStride)
            ? rowStride
            : throw new ArgumentException($"The pixels do not hold a {width}x{height} {format} image with stride {stride}.", "pixels");
    }
}
