using System.Buffers;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Abstractions.CodecSupport;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>
/// <see cref="IImageEncoder"/> for AVIF: the encoder abstraction's adapter over <see cref="AvifEncoder"/>. One frame makes
/// a still picture, several an animation. A frame's <see cref="ColorEncoding"/> and <see cref="ImageMetadata"/> (ICC, Exif,
/// XMP) override the options' own; an animation takes the first frame's.
/// <para>
/// 8-bit pixels are stored in 8 bits and 16-bit ones in 10 (12 when lossless), unless
/// <see cref="AvifEncodeOptions.BitDepth"/> says otherwise. Every frame of an animation has the first one's size
/// (<see cref="ArgumentException"/> from <see cref="IImageEncoderSession.Commit"/> otherwise); frames in different layouts
/// are encoded as RGBA. A frame given no duration shows for 100 ms.
/// </para>
/// </summary>
public sealed class AvifImageEncoder : IImageEncoder
{
    private static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(100);

    /// <summary>The registration for the facade's encoder registry, built from this type's method groups.</summary>
    public static ImageEncoderRegistration Registration { get; } = new()
    {
        Format = ImageFormat.Avif,
        GetClosestInputFormat = GetClosestInputFormat,
        Create = Create,
    };

    /// <inheritdoc />
    public static ImageFormat Format => ImageFormat.Avif;

    /// <inheritdoc />
    /// <remarks>AVIF stores straight alpha by default, so a premultiplied format becomes the straight one.</remarks>
    public static PixelFormat GetClosestInputFormat(PixelFormat requested) => requested.ToStraight();

    /// <inheritdoc />
    /// <remarks><paramref name="options"/> is an <see cref="AvifEncodeOptions"/>, or null for its defaults (lossy).</remarks>
    public static IImageEncoderSession Create(IBufferWriter<byte> output, EncodeOptions? options = null) =>
        new Session(output, options switch
        {
            null => new AvifEncodeOptions(),
            AvifEncodeOptions avif => avif,
            _ => throw new ArgumentException($"AVIF encoding takes AvifEncodeOptions, not {options.GetType().Name}.", nameof(options)),
        });

    private sealed class Session(IBufferWriter<byte> output, AvifEncodeOptions options) : BufferedEncoderSession(output)
    {
        public override int MaxFrames => int.MaxValue;

        protected override int MaxDimension => AvifEncoder.MaximumDimension;

        protected override void Encode(IReadOnlyList<BufferedFrame> frames, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = frames[0];
            var o = options;
            if (first.Color is not null)
                o = o with { Color = first.Color };
            if (first.Metadata is { } m)
            {
                o = o with
                {
                    IccProfile = m.Icc.IsEmpty ? o.IccProfile : m.Icc.ToArray(),
                    Exif = m.Exif.IsEmpty ? o.Exif : m.Exif.ToArray(),
                    Xmp = m.Xmp.IsEmpty ? o.Xmp : m.Xmp.ToArray(),
                };
            }
            if (frames.Count == 1)
            {
                WriteOutput(AvifEncoder.Encode(first.Pixels, first.Width, first.Height, first.Format, o, 0, cancellationToken));
                return;
            }

            var format = first.Format;
            foreach (var f in frames)
            {
                if (f.Width != first.Width || f.Height != first.Height)
                    throw new ArgumentException($"Every frame of an AVIF animation has the first one's size {first.Width}x{first.Height}, not {f.Width}x{f.Height}.");
                if (f.Format != format)
                    format = format.BytesPerSample == 2 || f.Format.BytesPerSample == 2 ? PixelFormat.Rgba64 : PixelFormat.Rgba32;
            }
            var canvas = new AvifAnimationFrame[frames.Count];
            for (int i = 0; i < canvas.Length; i++)
                canvas[i] = new(frames[i].PixelsAs(format).ToArray(), frames[i].Duration ?? DefaultDuration);
            WriteOutput(AvifEncoder.EncodeAnimation(canvas, first.Width, first.Height, format, o, cancellationToken));
        }
    }
}
