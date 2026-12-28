using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Abstractions.CodecSupport;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>
/// <see cref="IImageDecoder"/> and <see cref="IPlanarImageDecoder"/> adapter for AVIF,
/// bridging <see cref="AvifDecoder"/> into the <c>Sdcb.SimdCodecs</c> facade.
/// <para>
/// Decodes AV1 still images across Profiles 0, 1 and 2 (8, 10 and 12 bits; 4:2:0, 4:2:2, 4:4:4 and 4:0:0),
/// tiled <c>grid</c>, <c>iden</c>, <c>iovl</c> overlay, straight/premultiplied <c>auxl</c> alpha,
/// Superres, IntraBC, Film Grain, <c>clap</c>/<c>irot</c>/<c>imir</c> transforms, ICC/Exif/XMP/<c>thmb</c>
/// metadata, HDR PQ/HLG signalling, and ISO/IEC 21496-1 <c>tmap</c> gain maps.
/// </para>
/// </summary>
public sealed class AvifImageDecoder : IPlanarImageDecoder, IMultiFrameImageDecoder, IStreamingImageDecoder
{
    /// <summary>
    /// This codec's entry for <c>ImageCodecs</c> — its members bound by concrete method group for Mono AOT safety.
    /// </summary>
    public static ImageDecoderRegistration Registration { get; } = new()
    {
        Format = ImageFormat.Avif,
        CanDecode = CanDecode,
        TryReadInfo = TryReadInfo,
        TryGetClosestSize = TryGetClosestSize,
        TryDecode = TryDecode,
        Decode = Decode,
        TryDecodeInto = TryDecodeInto,
        TryReadMetadata = TryReadMetadata,
        TryDecodeThumbnail = TryDecodeThumbnail,
        TryReadPlanarInfo = TryReadPlanarInfo,
        TryDecodePlanes = TryDecodePlanes,
        TryOpenFrames = TryOpenFrames,
        CreateRowReader = CreateRowReader,
    };

    /// <inheritdoc />
    public static StreamingRowReader CreateRowReader(StreamInput input, PixelFormat format, DecodeOptions? options = null) =>
        new AvifRowReader(input, format, options);

    /// <summary>The <c>ftyp</c> box with its compatible brands.</summary>
    public static int SignatureLength => 64;

    /// <summary>
    /// True for an ISO-BMFF file whose <c>ftyp</c> box lists an AVIF brand (<c>avif</c> or <c>avis</c>).
    /// </summary>
    public static bool CanDecode(ReadOnlySpan<byte> header)
    {
        if (header.Length < 16 || !header[4..8].SequenceEqual("ftyp"u8))
            return false;
        int size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(header), (uint)header.Length);
        for (int at = 8; at + 4 <= size; at += at == 8 ? 8 : 4)
        {
            var brand = header.Slice(at, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8))
                return true;
        }
        return false;
    }

    /// <inheritdoc />
    public static bool TryReadInfo(ReadOnlySpan<byte> data, out ImageInfo info)
    {
        info = default;
        int frameCount = 1;
        AvifSequence? seq = null;
        if (CanDecode(data) && AvifSequence.TryParse(data, out seq) && seq.FrameCount > 0)
            frameCount = seq.FrameCount;

        if (!TryParse(data, out var container))
        {
            if (seq is null) return false;
            try
            {
                var (sw, sh) = seq.DisplaySize();
                int sDepth = seq.BitDepth;
                int sCh = seq.HasAlpha ? 4 : 3;
                info = new ImageInfo(sw, sh, sCh, sDepth > 8 ? SampleFormat.UInt16 : SampleFormat.UInt8)
                {
                    Format = ImageFormat.Avif,
                    BitDepth = sDepth,
                    FrameCount = frameCount,
                    ColorEncoding = ColorEncodingOfSequence(seq),
                };
                return true;
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
            {
                return false;
            }
        }
        try
        {
            AvifDecoder.EnsureCanvasDimensions(data, container);
            var (width, height) = container.DisplaySize();
            var colorEncoding = ColorEncodingOf(data, container);
            bool hasThumb = AvifMetadata.FindThumbnail(container) is not null;

            if (HasSdrGainMap(container))
            {
                info = new ImageInfo(width, height, 3, SampleFormat.Float32)
                {
                    Format = ImageFormat.Avif,
                    FrameCount = frameCount,
                    ColorEncoding = new ColorEncoding
                    {
                        Primaries = colorEncoding.Primaries,
                        Transfer = TransferFunction.Linear,
                        Float = FloatSemantics.DisplayReferred,
                    },
                    HasThumbnail = hasThumb,
                };
                return true;
            }

            int depth = container.BitDepth;
            int channels = container.HasAlpha ? 4 : 3;
            info = new ImageInfo(width, height, channels, depth > 8 ? SampleFormat.UInt16 : SampleFormat.UInt8)
            {
                Format = ImageFormat.Avif,
                BitDepth = depth,
                FrameCount = frameCount,
                ColorEncoding = colorEncoding,
                HasThumbnail = hasThumb,
            };
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public static bool TryOpenFrames(ReadOnlyMemory<byte> data, [NotNullWhen(true)] out IImageFrameReader? reader)
    {
        if (AvifFrameReader.TryOpen(data, out var avifReader))
        {
            reader = avifReader;
            return true;
        }
        reader = null;
        return false;
    }

    private static ColorEncoding ColorEncodingOfSequence(AvifSequence seq)
    {
        if (seq.NclxColour is { } nclx)
        {
            return new ColorEncoding
            {
                Primaries = (ColorPrimaries)(nclx.ColourPrimaries is >= 0 and <= 255 ? nclx.ColourPrimaries : 2),
                Transfer = (TransferFunction)(nclx.TransferCharacteristics is >= 0 and <= 255 ? nclx.TransferCharacteristics : 2),
                FullRange = true,
            };
        }
        if (seq.IccProfile is not null)
            return IccPrimaries.Encoding(seq.IccProfile) ?? ColorEncoding.AssumedSrgb;
        return ColorEncoding.AssumedSrgb;
    }

    /// <inheritdoc />
    public static bool TryGetClosestSize(ReadOnlySpan<byte> data, int requestedWidth, int requestedHeight,
        out int width, out int height, out int scaleDenominator) =>
        ImageDecoderFallback.TryGetStoredSize(TryReadInfo, data, out width, out height, out scaleDenominator);

    /// <inheritdoc />
    public static bool TryDecode(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IDecodedImage? image,
        DecodeOptions? options = null, CancellationToken cancellationToken = default) =>
        ImageDecoderFallback.TryDecode(Decode, data, out image, options, cancellationToken);

    /// <inheritdoc />
    public static IDecodedImage Decode(ReadOnlySpan<byte> data, DecodeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var container = Parse(data);
        (int Width, int Height) size;
        try
        {
            AvifDecoder.EnsureCanvasDimensions(data, container);
            size = container.DisplaySize();
        }
        catch (Exception e) when (e is ArgumentException or OverflowException)
        {
            throw Undecodable(e);
        }

        options?.Validate(size.Width, size.Height);
        cancellationToken.ThrowIfCancellationRequested();

        var colorEncoding = ColorEncodingOf(data, container);
        var metadata = AvifMetadata.Read(data, container);

        if (HasSdrGainMap(container))
        {
            try
            {
                var baseRaster = DecodeContainerToRaster(data, container, colorEncoding, metadata, cancellationToken);
                var gmContainer = AvifContainer.Parse(data, container.GainMapItemId);
                AvifDecoder.EnsureCanvasDimensions(data, gmContainer);
                var gmRaster = DecodeContainerToRaster(data, gmContainer, ColorEncoding.AssumedSrgb, ImageMetadata.Empty, cancellationToken);
                IDecodedImage hdr = new AvifGainMapDecodedImage(
                    baseRaster, gmRaster, container.GainMapMetadata!, colorEncoding.Primaries, metadata);
                return DecodeOptions.Apply(hdr, options);
            }
            catch (Exception e) when (e is ArgumentException or OverflowException)
            {
                throw Undecodable(e);
            }
        }

        try
        {
            // A region is decoded natively: only the grid cells it needs are decoded, only its pixels converted. A
            // scale boxes the pixels its region's boxes cover (all of them without a region).
            int factor = options?.ScaleDenominator ?? 1;
            PixelRect? region = options?.Region;
            if (factor > 1)
            {
                PixelRect srcRect = region is { } scaledRegion
                    ? BoxDownscaler.GetSourceRect(scaledRegion, size.Width, size.Height, factor)
                    : new PixelRect(0, 0, size.Width, size.Height);
                if (TryDecodeScaledGridToRaster(data, container, srcRect, factor, colorEncoding, metadata, options!.Pool,
                        cancellationToken, out RasterImage? scaledRaster))
                {
                    return scaledRaster;
                }
                region = srcRect;
            }
            var raster = DecodeContainerToRaster(data, container, colorEncoding, metadata, cancellationToken, region);
            if (factor == 1)
                return raster;
            using (raster)
                return BoxDownscaler.Downscale(raster, factor, pool: options!.Pool);
        }
        catch (Exception e) when (e is ArgumentException or OverflowException)
        {
            throw Undecodable(e);
        }
    }

    /// <inheritdoc />
    public static bool TryDecodeInto(ReadOnlySpan<byte> data, Span<byte> destination, int stride, PixelFormat format,
        DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (!TryParse(data, out var container)) return false;
        (int Width, int Height) size;
        ColorEncoding colorEncoding;
        try
        {
            AvifDecoder.EnsureCanvasDimensions(data, container);
            size = container.DisplaySize();
            colorEncoding = ColorEncodingOf(data, container);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }

        options?.Validate(size.Width, size.Height);
        if (colorEncoding.Transfer is TransferFunction.Pq or TransferFunction.Hlg)
            return false;

        var (outW, outH) = options?.GetOutputSize(size.Width, size.Height) ?? size;
        if (!PixelConverter.TryGetLayout(outW, outH, format, stride, destination.Length, out int rowStride))
            return false;

        try
        {
            if (options is null || options.ScaleDenominator == 1)
            {
                // The region (or the whole image) straight into the destination.
                DecodeContainerInto(data, container, destination, rowStride, format, options?.Region, cancellationToken);
                return true;
            }
            using var scaled = Decode(data, options, cancellationToken);
            return scaled.TryCopyTo(destination, rowStride, format);
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public static bool TryReadMetadata(ReadOnlySpan<byte> data, [NotNullWhen(true)] out ImageMetadata? metadata)
    {
        metadata = null;
        if (!TryParse(data, out var container)) return false;
        metadata = AvifMetadata.Read(data, container);
        return true;
    }

    /// <inheritdoc />
    public static bool TryDecodeThumbnail(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IDecodedImage? thumbnail)
    {
        thumbnail = null;
        if (!TryParse(data, out var container) || AvifMetadata.FindThumbnail(container) is not { } thumbItem)
            return false;
        try
        {
            var thumb = AvifContainer.Parse(data, thumbItem.Id);
            AvifDecoder.EnsureCanvasDimensions(data, thumb);
            var enc = ColorEncodingOf(data, thumb);
            var meta = thumb.IccProfile is { Length: > 0 } icc ? new ImageMetadata { Icc = icc } : ImageMetadata.Empty;
            thumbnail = DecodeContainerToRaster(data, thumb, enc, meta, CancellationToken.None);
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public static bool TryReadPlanarInfo(ReadOnlySpan<byte> data, out PlanarInfo info)
    {
        info = default;
        if (!TryParse(data, out var container) || container.Transforms.Count != 0 || container.Overlay is not null)
            return false;
        if (container.Primary.TileConfigs[0].Monochrome)
            return false;
        try
        {
            AvifDecoder.EnsureCanvasDimensions(data, container);
            info = PlanarInfoOf(data, container);
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public static bool TryDecodePlanes(ReadOnlySpan<byte> data, Span<ushort> y, Span<ushort> cb, Span<ushort> cr,
        CancellationToken cancellationToken = default)
    {
        if (!TryParse(data, out var container) || container.Transforms.Count != 0 || container.Overlay is not null)
            return false;
        if (container.Primary.TileConfigs[0].Monochrome)
            return false;
        try
        {
            AvifDecoder.EnsureCanvasDimensions(data, container);
            var info = PlanarInfoOf(data, container);
            if (y.Length < info.LumaLength || cb.Length < info.ChromaLength || cr.Length < info.ChromaLength)
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            var planes = AvifDecoder.DecodePlanes(data, container);
            planes.Y.AsSpan(0, info.LumaLength).CopyTo(y);
            planes.Cb!.AsSpan(0, info.ChromaLength).CopyTo(cb);
            planes.Cr!.AsSpan(0, info.ChromaLength).CopyTo(cr);
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    private static bool TryDecodeScaledGridToRaster(
        ReadOnlySpan<byte> data,
        AvifContainer container,
        PixelRect srcRect,
        int factor,
        ColorEncoding colorEncoding,
        ImageMetadata metadata,
        System.Buffers.ArrayPool<byte>? pool,
        CancellationToken cancellationToken,
        [NotNullWhen(true)] out RasterImage? image)
    {
        image = null;
        if (container.Overlay is not null || container.Primary.Tiles.Count <= 1)
            return false;

        int outW = (int)(((long)srcRect.Width + factor - 1) / factor);
        int outH = (int)(((long)srcRect.Height + factor - 1) / factor);
        int depth = container.BitDepth;
        bool hasAlpha = container.HasAlpha;
        bool wide = depth > 8;
        int channels = hasAlpha ? 4 : 3;
        PixelFormat format = (wide, hasAlpha) switch
        {
            (false, true) => PixelFormat.Rgba32,
            (false, false) => PixelFormat.Rgb24,
            (true, true) => PixelFormat.Rgba64,
            _ => PixelFormat.Rgb48,
        };
        AvifDecoder.EnsureFitsOneBuffer(outW, outH, format.BytesPerPixel);

        RasterImage raster = RasterImage.Create(outW, outH, channels, wide ? SampleFormat.UInt16 : SampleFormat.UInt8,
            pool, colorEncoding, bitDepth: wide && depth < 16 ? depth : 0, metadata: metadata);
        try
        {
            if (!AvifDecoder.TryDecodeGridScaled(data, container, srcRect, factor, format, raster.WritablePixels,
                    outW * format.BytesPerPixel, cancellationToken))
            {
                raster.Dispose();
                return false;
            }
            image = raster;
            return true;
        }
        catch
        {
            raster.Dispose();
            throw;
        }
    }

    private static RasterImage DecodeContainerToRaster(
        ReadOnlySpan<byte> data,
        AvifContainer container,
        ColorEncoding colorEncoding,
        ImageMetadata metadata,
        CancellationToken cancellationToken,
        PixelRect? region = null)
    {
        var (w, h) = region is { } r ? (r.Width, r.Height) : container.DisplaySize();
        int depth = container.BitDepth;
        bool hasAlpha = container.HasAlpha;
        bool wide = depth > 8;
        int channels = hasAlpha ? 4 : 3;
        var format = (wide, hasAlpha) switch
        {
            (false, true) => PixelFormat.Rgba32,
            (false, false) => PixelFormat.Rgb24,
            (true, true) => PixelFormat.Rgba64,
            _ => PixelFormat.Rgb48,
        };
        byte[] pixels = new byte[AvifDecoder.EnsureFitsOneBuffer(w, h, format.BytesPerPixel)];
        DecodeContainerInto(data, container, pixels, w * format.BytesPerPixel, format, region, cancellationToken);
        return RasterImage.Wrap(w, h, channels, wide ? SampleFormat.UInt16 : SampleFormat.UInt8, pixels, colorEncoding,
            bitDepth: wide && depth < 16 ? depth : 0, metadata: metadata);
    }

    /// <summary>
    /// The whole image, or <paramref name="region"/> of it, straight into a <c>TryDecodeInto</c> destination (laid
    /// out by <see cref="PixelConverter.TryGetLayout"/>): rendered to RGBA8 (8-bit) or RGBA16 (deeper) and converted
    /// to <paramref name="format"/> row by row as it is rendered, so no image-sized intermediate exists, except under
    /// <c>clap</c> / <c>irot</c> / <c>imir</c>, whose RGBA (of the region) is converted once at the end, and for an
    /// <c>iovl</c> overlay, which is composed whole.
    /// Converting each row gives what converting the whole RGBA gives; the RGBA of an image without alpha is opaque.
    /// </summary>
    private static void DecodeContainerInto(ReadOnlySpan<byte> data, AvifContainer container, Span<byte> destination,
        int rowStride, PixelFormat format, PixelRect? region, CancellationToken cancellationToken)
    {
        var (w, h) = region is { } r ? (r.Width, r.Height) : container.DisplaySize();
        bool wide = container.BitDepth > 8;
        var output = wide ? AvifRgbOutput.Rgba16 : AvifRgbOutput.Rgba8;
        var source = wide ? PixelFormat.Rgba64 : PixelFormat.Rgba32;
        if (format == source)
        {
            AvifDecoder.DecodeContainerRgba(data, container, output, destination, rowStride, region, convertTo: null, cancellationToken);
            return;
        }
        if (container.Transforms.Count == 0 || container.Overlay is not null)
        {
            // An overlay is composed whole and its region converted on the way out.
            AvifDecoder.DecodeContainerRgba(data, container, output, destination, rowStride, region, format, cancellationToken);
            return;
        }
        int row = w * source.BytesPerPixel;
        byte[] rgba = new byte[AvifDecoder.EnsureFitsOneBuffer(w, h, source.BytesPerPixel)];
        AvifDecoder.DecodeContainerRgba(data, container, output, rgba, row, region, convertTo: null, cancellationToken);
        PixelConverter.Convert(rgba, row, source, destination, rowStride, format, w, h);
    }

    internal static bool HasSdrGainMap(AvifContainer container) =>
        container.GainMapMetadata is { } gm && gm.BaseHdrHeadroom <= gm.AlternateHdrHeadroom;

    private static PlanarInfo PlanarInfoOf(ReadOnlySpan<byte> data, AvifContainer container)
    {
        var cfg = container.Primary.TileConfigs[0];
        var seq = AvifDecoder.TryReadSequenceHeader(data, container);
        int matrix = container.NclxColour is { } nclx ? nclx.MatrixCoefficients : seq?.MatrixCoefficients ?? 2;
        bool fullRange = container.NclxColour is { } nclx2 ? nclx2.FullRange : seq?.ColorRangeFull ?? false;
        int csp = seq?.ChromaSamplePosition ?? cfg.ChromaSamplePosition;
        var chromaLoc = csp switch
        {
            1 => ChromaLocation.Left,
            2 => ChromaLocation.TopLeft,
            _ => ChromaLocation.Left,
        };
        return new PlanarInfo(
            container.Primary.CanvasWidth,
            container.Primary.CanvasHeight,
            1 << cfg.SubsamplingX,
            1 << cfg.SubsamplingY,
            cfg.BitDepth,
            (MatrixCoefficients)(matrix is >= 0 and <= 255 ? matrix : 2),
            fullRange,
            chromaLoc);
    }

    internal static ColorEncoding ColorEncodingOf(ReadOnlySpan<byte> data, AvifContainer container)
    {
        int primaries, transfer;
        if (container.NclxColour is { } nclx)
        {
            (primaries, transfer) = (nclx.ColourPrimaries, nclx.TransferCharacteristics);
        }
        else if (container.IccProfile is not null)
        {
            return IccPrimaries.Encoding(container.IccProfile) ?? ColorEncoding.AssumedSrgb;
        }
        else
        {
            var seq = AvifDecoder.TryReadSequenceHeader(data, container);
            if (seq is null || (seq.ColorPrimaries == 2 && seq.TransferCharacteristics == 2))
                return ColorEncoding.AssumedSrgb;
            (primaries, transfer) = (seq.ColorPrimaries, seq.TransferCharacteristics);
        }

        return new ColorEncoding
        {
            Primaries = (ColorPrimaries)(primaries is >= 0 and <= 255 ? primaries : 2),
            Transfer = (TransferFunction)(transfer is >= 0 and <= 255 ? transfer : 2),
            FullRange = true,
        };
    }

    private static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out AvifContainer? container)
    {
        try
        {
            container = Parse(data);
            return true;
        }
        catch (InvalidDataException)
        {
            container = null;
            return false;
        }
    }

    private static AvifContainer Parse(ReadOnlySpan<byte> data)
    {
        if (!CanDecode(data))
            throw new InvalidDataException("The data does not start with an 'ftyp' box listing an AVIF brand.");
        try
        {
            return AvifContainer.Parse(data);
        }
        catch (Exception e) when (e is ArgumentException or OverflowException)
        {
            throw Undecodable(e);
        }
    }

    private static InvalidDataException Undecodable(Exception e) =>
        new($"The AVIF data is invalid: {e.Message}", e);
}
