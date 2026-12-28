using System.Buffers;
using System.Buffers.Binary;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Abstractions.CodecSupport;
using Sdcb.SimdCodecs.Avif.Av1;
using Sdcb.SimdCodecs.Avif.Isobmff;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>
/// Rolling tile-row window over an AVIF <c>grid</c> whose placement keeps rows (<see cref="AvifPlacement.KeepsRows"/>):
/// keeps at most three primary grid rows (current plus one above/below for subsampled vertical chroma) and the
/// overlapping alpha grid rows in memory at once, decoding each newly entered grid row in parallel and releasing
/// previous rows as soon as the render cursor leaves them.
/// </summary>
internal sealed class AvifGridRowWindow : IDisposable
{
    private readonly AvifContainer _container;
    private readonly AvifContainer.ImagePlan _plan;
    private readonly AvifContainer.ImagePlan? _alphaPlan;
    private readonly (int Width, int Height) _tileSize;
    private readonly (int Width, int Height)? _alphaTileSize;
    private readonly int _srcX0;
    private readonly int _srcX1;
    private readonly int _colStart;
    private readonly int _colEnd;
    private readonly int _alphaColStart;
    private readonly int _alphaColEnd;
    private readonly int _reach;
    private readonly AvifRgbOutput _output;

    private readonly Av1Picture?[] _primaryPics;
    private readonly bool[] _primaryRowLoaded;
    private readonly Av1Picture?[]? _alphaPics;
    private readonly bool[]? _alphaRowLoaded;

    private Av1Picture? _firstPrimary;
    private Av1Picture? _firstAlpha;
    private IBandRenderer? _renderer;
    private bool _disposed;

    private interface IBandRenderer
    {
        void SetPrimaryCell(int index, Av1Picture pic);
        void ClearPrimaryCell(int index);
        void SetAlphaCell(int index, Av1Picture pic);
        void ClearAlphaCell(int index);
        void Render(int x0, int y0, int x1, int y1, in AvifPlacement placement, Span<byte> destination, int stride,
            bool parallel, PixelFormat? convertTo);
    }

    private sealed class BandRenderer<TC, TA>(AvifCanvas<TC> color, AvifCanvas<TA>? alpha, in AvifColorSetup setup, AvifRgbOutput output)
        : IBandRenderer where TC : unmanaged where TA : unmanaged
    {
        private readonly AvifRenderer<TC, TA> _inner = new(color, alpha, setup, output);

        public void SetPrimaryCell(int index, Av1Picture pic) => color.SetCell(index, pic);
        public void ClearPrimaryCell(int index) => color.ClearCell(index);
        public void SetAlphaCell(int index, Av1Picture pic) => alpha?.SetCell(index, pic);
        public void ClearAlphaCell(int index) => alpha?.ClearCell(index);
        public void Render(int x0, int y0, int x1, int y1, in AvifPlacement placement, Span<byte> destination, int stride,
            bool parallel, PixelFormat? convertTo) =>
            _inner.Render(x0, y0, x1, y1, placement, destination, stride, parallel, convertTo);
    }

    internal AvifGridRowWindow(
        AvifContainer container,
        (int Width, int Height) tileSize,
        (int Width, int Height)? alphaTileSize,
        int srcX0,
        int srcX1,
        AvifRgbOutput output)
    {
        _container = container;
        _plan = container.Primary;
        _alphaPlan = container.Alpha;
        _tileSize = tileSize;
        _alphaTileSize = alphaTileSize;
        _srcX0 = srcX0;
        _srcX1 = srcX1;
        _output = output;

        AvifContainer.Av1Config cfg0 = _plan.TileConfigs[0];
        bool subsampled = !cfg0.Monochrome && (cfg0.SubsamplingX | cfg0.SubsamplingY) != 0;
        int margin = subsampled ? AvifDecoder.ChromaMargin : 0;
        _reach = subsampled ? 1 : 0;

        int cols = _plan.GridColumns;
        _colStart = Math.Clamp((srcX0 - margin) / tileSize.Width, 0, cols - 1);
        _colEnd = Math.Clamp((srcX1 - 1 + margin) / tileSize.Width, 0, cols - 1);
        _primaryPics = new Av1Picture?[_plan.Tiles.Count];
        _primaryRowLoaded = new bool[_plan.GridRows];

        if (_alphaPlan is not null)
        {
            _alphaPics = new Av1Picture?[_alphaPlan.Tiles.Count];
            _alphaRowLoaded = new bool[_alphaPlan.GridRows];
            if (_alphaPlan.Tiles.Count == 1)
            {
                _alphaColStart = 0;
                _alphaColEnd = 0;
            }
            else
            {
                (int aw, int _) = alphaTileSize!.Value;
                int acols = _alphaPlan.GridColumns;
                _alphaColStart = Math.Clamp(srcX0 / aw, 0, acols - 1);
                _alphaColEnd = Math.Clamp((srcX1 - 1) / aw, 0, acols - 1);
            }
        }
    }

    internal int PrimaryColStart => _colStart;
    internal int PrimaryColEnd => _colEnd;
    internal int AlphaColStart => _alphaColStart;
    internal int AlphaColEnd => _alphaColEnd;
    internal int PrimaryTileHeight => _tileSize.Height;

    /// <summary>Grid rows of the primary image needed to render canvas rows [<paramref name="y0"/>, <paramref name="y1"/>).</summary>
    internal (int MinRow, int MaxRow) PrimaryRowRange(int y0, int y1)
    {
        int gy0 = Math.Clamp(y0 / _tileSize.Height, 0, _plan.GridRows - 1);
        int gy1 = Math.Clamp((y1 - 1) / _tileSize.Height, 0, _plan.GridRows - 1);
        return (Math.Max(0, gy0 - _reach), Math.Min(_plan.GridRows - 1, gy1 + _reach));
    }

    /// <summary>Grid rows of the alpha image needed to render canvas rows [<paramref name="y0"/>, <paramref name="y1"/>).</summary>
    internal (int MinRow, int MaxRow) AlphaRowRange(int y0, int y1)
    {
        if (_alphaPlan is null)
            return (0, -1);
        if (_alphaPlan.Tiles.Count == 1)
            return (0, 0);
        int ah = _alphaTileSize!.Value.Height;
        int ay0 = Math.Clamp(y0 / ah, 0, _alphaPlan.GridRows - 1);
        int ay1 = Math.Clamp((y1 - 1) / ah, 0, _alphaPlan.GridRows - 1);
        return (ay0, ay1);
    }

    internal bool IsPrimaryRowLoaded(int gy) => _primaryRowLoaded[gy];
    internal bool IsAlphaRowLoaded(int agy) => _alphaRowLoaded is not null && _alphaRowLoaded[agy];

    /// <summary>Releases primary and alpha grid rows strictly above the active ranges.</summary>
    internal void ReleaseBefore(int minPrimaryRow, int minAlphaRow)
    {
        int cols = _plan.GridColumns;
        for (int gy = 0; gy < minPrimaryRow; gy++)
        {
            if (!_primaryRowLoaded[gy])
                continue;
            int rowBase = gy * cols;
            for (int col = _colStart; col <= _colEnd; col++)
            {
                int idx = rowBase + col;
                _renderer?.ClearPrimaryCell(idx);
                Av1Picture? pic = _primaryPics[idx];
                _primaryPics[idx] = null;
                if (pic is not null && !ReferenceEquals(pic, _firstPrimary))
                    pic.Dispose();
            }
            _primaryRowLoaded[gy] = false;
        }

        if (_alphaPlan is not null && _alphaRowLoaded is not null && _alphaPics is not null)
        {
            int acols = _alphaPlan.GridColumns;
            for (int agy = 0; agy < minAlphaRow; agy++)
            {
                if (!_alphaRowLoaded[agy])
                    continue;
                int rowBase = agy * acols;
                for (int col = _alphaColStart; col <= _alphaColEnd; col++)
                {
                    int idx = rowBase + col;
                    _renderer?.ClearAlphaCell(idx);
                    Av1Picture? pic = _alphaPics[idx];
                    _alphaPics[idx] = null;
                    if (pic is not null && !ReferenceEquals(pic, _firstAlpha))
                        pic.Dispose();
                }
                _alphaRowLoaded[agy] = false;
            }
        }
    }

    /// <summary>Decodes and installs one primary grid row from pre-fetched tile payloads and configs.</summary>
    internal void DecodePrimaryRow(int gy, byte[][] payloads, byte[][] configs)
    {
        int count = _colEnd - _colStart + 1;
        Av1Picture[] decoded = DecodeRowParallel(payloads, configs, count);
        int rowBase = gy * _plan.GridColumns;
        try
        {
            for (int k = 0; k < count; k++)
            {
                Av1Picture pic = decoded[k];
                _firstPrimary ??= pic;
                AvifDecoder.CheckCell(pic, _firstPrimary, _plan, _tileSize, _plan.CanvasWidth, _plan.CanvasHeight, lumaOnly: false);
                int idx = rowBase + _colStart + k;
                _primaryPics[idx] = pic;
                _renderer?.SetPrimaryCell(idx, pic);
            }
            _primaryRowLoaded[gy] = true;
        }
        catch
        {
            for (int k = 0; k < count; k++)
            {
                int idx = rowBase + _colStart + k;
                if (_primaryPics[idx] is null && !ReferenceEquals(decoded[k], _firstPrimary))
                    decoded[k]?.Dispose();
            }
            throw;
        }
    }

    /// <summary>Decodes and installs one alpha grid row from pre-fetched tile payloads and configs.</summary>
    internal void DecodeAlphaRow(int agy, byte[][] payloads, byte[][] configs)
    {
        AvifContainer.ImagePlan alphaPlan = _alphaPlan!;
        int count = _alphaColEnd - _alphaColStart + 1;
        Av1Picture[] decoded = DecodeRowParallel(payloads, configs, count);
        int rowBase = agy * alphaPlan.GridColumns;
        try
        {
            for (int k = 0; k < count; k++)
            {
                Av1Picture pic = decoded[k];
                if (_firstAlpha is null)
                {
                    _firstAlpha = pic;
                    if (alphaPlan.CanvasWidth == 0 || alphaPlan.CanvasHeight == 0)
                    {
                        alphaPlan.CanvasWidth = pic.Width;
                        alphaPlan.CanvasHeight = pic.Height;
                    }
                    if (alphaPlan.CanvasWidth != _plan.CanvasWidth || alphaPlan.CanvasHeight != _plan.CanvasHeight)
                        throw new InvalidDataException($"AVIF alpha canvas {alphaPlan.CanvasWidth}x{alphaPlan.CanvasHeight} does not match primary {_plan.CanvasWidth}x{_plan.CanvasHeight}.");
                }
                AvifDecoder.CheckCell(pic, _firstAlpha, alphaPlan, alphaPlan.Tiles.Count > 1 ? _alphaTileSize : null,
                    _plan.CanvasWidth, _plan.CanvasHeight, lumaOnly: true);
                int idx = rowBase + _alphaColStart + k;
                _alphaPics![idx] = pic;
                _renderer?.SetAlphaCell(idx, pic);
            }
            _alphaRowLoaded![agy] = true;
        }
        catch
        {
            for (int k = 0; k < count; k++)
            {
                int idx = rowBase + _alphaColStart + k;
                if (_alphaPics![idx] is null && !ReferenceEquals(decoded[k], _firstAlpha))
                    decoded[k]?.Dispose();
            }
            throw;
        }
    }

    /// <summary>Renders canvas rows [<paramref name="y0"/>, <paramref name="y1"/>) (all needed rows must be loaded).</summary>
    internal void RenderRows(int y0, int y1, Span<byte> destination, int stride, PixelFormat? convertTo)
    {
        if ((AvifDiagnostics.Ablation & AvifAblation.SkipColor) != 0)
            return;
        EnsureRenderer();
        int width = _srcX1 - _srcX0;
        AvifPlacement placement = new(1, 0, -_srcX0, 0, 1, -y0, width, y1 - y0);
        _renderer!.Render(_srcX0, y0, _srcX1, y1, placement, destination, stride, parallel: y1 - y0 >= 8, convertTo);
    }

    private void EnsureRenderer()
    {
        if (_renderer is not null)
            return;
        Av1Picture first = _firstPrimary!;
        Av1Picture? firstAlpha = _firstAlpha;
        AvifColorSetup setup = AvifDecoder.SetupOf(_container, first, firstAlpha);
        bool alphaBytes = firstAlpha?.BytePlanes ?? first.BytePlanes;
        _renderer = (first.BytePlanes, alphaBytes) switch
        {
            (true, true) => CreateRenderer<byte, byte>(first, firstAlpha, setup),
            (true, false) => CreateRenderer<byte, ushort>(first, firstAlpha, setup),
            (false, true) => CreateRenderer<ushort, byte>(first, firstAlpha, setup),
            (false, false) => CreateRenderer<ushort, ushort>(first, firstAlpha, setup),
        };
    }

    private IBandRenderer CreateRenderer<TC, TA>(Av1Picture first, Av1Picture? firstAlpha, in AvifColorSetup setup)
        where TC : unmanaged where TA : unmanaged
    {
        AvifCanvas<TC> color = new(_plan.CanvasWidth, _plan.CanvasHeight, first.Width, first.Height,
            _plan.GridColumns, _plan.GridRows, first.SubsamplingX, first.SubsamplingY, first.Monochrome);
        for (int i = 0; i < _primaryPics.Length; i++)
        {
            if (_primaryPics[i] is { } p)
                color.SetCell(i, p);
        }

        AvifCanvas<TA>? alpha = null;
        if (_alphaPlan is not null && firstAlpha is not null && _alphaPics is not null)
        {
            alpha = new AvifCanvas<TA>(_alphaPlan.CanvasWidth, _alphaPlan.CanvasHeight, firstAlpha.Width, firstAlpha.Height,
                _alphaPlan.GridColumns, _alphaPlan.GridRows, firstAlpha.SubsamplingX, firstAlpha.SubsamplingY, monochrome: true);
            for (int i = 0; i < _alphaPics.Length; i++)
            {
                if (_alphaPics[i] is { } p)
                    alpha.SetCell(i, p);
            }
        }
        return new BandRenderer<TC, TA>(color, alpha, setup, _output);
    }

    private static Av1Picture[] DecodeRowParallel(byte[][] payloads, byte[][] configs, int count)
    {
        Av1Picture[] pics = new Av1Picture[count];
        try
        {
            if (count == 1)
            {
                pics[0] = Av1FrameDecoder.DecodeStill(payloads[0], configs[0]);
            }
            else
            {
                AvifDecoder.RunParallel(() => Parallel.For(0, count, AvifDiagnostics.ParallelOptions, k =>
                {
                    pics[k] = Av1FrameDecoder.DecodeStill(payloads[k], configs[k]);
                }));
            }
            return pics;
        }
        catch
        {
            for (int k = 0; k < count; k++)
                pics[k]?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (int i = 0; i < _primaryPics.Length; i++)
        {
            Av1Picture? pic = _primaryPics[i];
            _primaryPics[i] = null;
            if (pic is not null && !ReferenceEquals(pic, _firstPrimary))
                pic.Dispose();
        }
        _firstPrimary?.Dispose();
        _firstPrimary = null;

        if (_alphaPics is not null)
        {
            for (int i = 0; i < _alphaPics.Length; i++)
            {
                Av1Picture? pic = _alphaPics[i];
                _alphaPics[i] = null;
                if (pic is not null && !ReferenceEquals(pic, _firstAlpha))
                    pic.Dispose();
            }
        }
        _firstAlpha?.Dispose();
        _firstAlpha = null;
    }
}

/// <summary>
/// <see cref="AvifImageDecoder.CreateRowReader"/>: streams multi-tile AVIF <c>grid</c> images from a seekable stream
/// one tile-row band at a time using <see cref="StreamInput.Seek"/>, supporting <see cref="DecodeOptions.Region"/> and
/// <see cref="DecodeOptions.ScaleDenominator"/> (via <see cref="BoxDownscaler"/>) with bounded memory even on
/// gigapixel grids. Non-seekable streams, single-tile images, overlays, animations, gain maps, HDR PQ/HLG, and
/// rotated/mirrored grids fall back behind the same API.
/// </summary>
internal sealed class AvifRowReader(StreamInput input, PixelFormat format, DecodeOptions? options)
    : StreamingRowReader(input, format)
{
    private const long MaxFtypBytes = 64 * 1024;
    private const long MaxMetaBytes = 64 * 1024 * 1024;
    private const int MaxTopLevelBoxes = 4096;
    private const int MaxScaleChunkBytes = 4 << 20;

    private enum HeaderPhase
    {
        ScanBoxes,
        ReadFtyp,
        ReadMeta,
        ResolveExternalGrids,
        ReadFirstTileSeq,
        ReadWholeForFallback,
    }

    private HeaderPhase _phase = HeaderPhase.ScanBoxes;
    private long _boxPos;
    private int _boxesSeen;
    private long _ftypOffset = -1;
    private int _ftypLength;
    private long _metaOffset = -1;
    private int _metaLength;
    private bool _hasMoov;

    private byte[]? _metaBytes;
    private ItemContainer? _items;
    private List<ItemContainer.Item>? _externalGridItems;
    private int _externalGridIndex;
    private AvifContainer? _container;
    private byte[]? _firstTileBytes;

    // Streaming grid state.
    private AvifGridRowWindow? _window;
    private PixelFormat _nativeFormat;
    private PixelFormat? _directConvertTo;
    private int _srcX0;
    private int _srcY0;
    private int _srcY1;
    private int _nextCanvasY;
    private int _scaleFactor = 1;
    private BoxDownscaler? _downscaler;
    private byte[]? _scaleChunk;
    private byte[]? _scaledRow;

    // Incremental tile fetch state for one grid row (primary or alpha).
    private bool _fetchingAlpha;
    private int _fetchingRow = -1;
    private int _fetchCol;
    private int _fetchExtentIndex;
    private int _fetchExtentWritten;
    private byte[]? _fetchTileBuf;
    private byte[][]? _fetchPayloads;
    private byte[][]? _fetchConfigs;

    protected override OperationStatus DecodeHeader(ReadOnlySpan<byte> input, bool isFinal, out int consumed,
        out ImageInfo info, out int width, out int height)
    {
        consumed = 0;
        info = default;
        width = height = 0;

        long length = Input.Length;
        if (length < 0)
        {
            if (!isFinal)
                return OperationStatus.NeedMoreData;
            if (!AvifImageDecoder.TryReadInfo(input, out info))
                ThrowAvifDecodeFailure(input);
            return Fallback(info, out width, out height);
        }

        if (_phase == HeaderPhase.ReadWholeForFallback)
        {
            if (!isFinal)
                return OperationStatus.NeedMoreData;
            if (!AvifImageDecoder.TryReadInfo(input, out info))
                ThrowAvifDecodeFailure(input);
            return Fallback(info, out width, out height);
        }

        if (_phase == HeaderPhase.ScanBoxes)
        {
            while (_boxPos < length)
            {
                if (++_boxesSeen > MaxTopLevelBoxes)
                    throw new InvalidDataException("Too many top-level boxes in AVIF container.");
                long remain = length - _boxPos;
                if (remain < 8)
                    throw new InvalidDataException($"Malformed box header at offset {_boxPos}.");
                int peek = (int)Math.Min(16, remain);
                if (!Fetch(_boxPos, peek))
                    return OperationStatus.NeedMoreData;

                ReadOnlySpan<byte> hdr = Input.Buffered[..peek];
                uint rawSize = BinaryPrimitives.ReadUInt32BigEndian(hdr);
                uint type = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..]);
                long boxSize;
                if (rawSize == 0)
                {
                    boxSize = remain;
                }
                else if (rawSize == 1)
                {
                    if (peek < 16)
                        throw new InvalidDataException($"Truncated extended box header at offset {_boxPos}.");
                    ulong ext = BinaryPrimitives.ReadUInt64BigEndian(hdr[8..]);
                    if (ext < 16 || ext > (ulong)remain)
                        throw new InvalidDataException($"Invalid extended box size at offset {_boxPos}.");
                    boxSize = (long)ext;
                }
                else
                {
                    if (rawSize < 8 || rawSize > remain)
                        throw new InvalidDataException($"Invalid box size at offset {_boxPos}.");
                    boxSize = rawSize;
                }

                if (type == BoxReader.BoxFtyp && _ftypOffset < 0)
                {
                    if (boxSize > MaxFtypBytes)
                        throw new InvalidDataException("The 'ftyp' box is too large.");
                    _ftypOffset = _boxPos;
                    _ftypLength = (int)boxSize;
                }
                else if (type == BoxReader.BoxMeta)
                {
                    if (boxSize > MaxMetaBytes)
                        throw new InvalidDataException("The 'meta' box is too large.");
                    _metaOffset = _boxPos;
                    _metaLength = (int)boxSize;
                }
                else if (type == 0x6D6F6F76 /* 'moov' */)
                {
                    _hasMoov = true;
                }

                _boxPos += boxSize;
            }

            if (_hasMoov || _metaOffset < 0)
            {
                _phase = HeaderPhase.ReadWholeForFallback;
                Input.Rewind(0);
                return OperationStatus.NeedMoreData;
            }

            _metaBytes = new byte[_ftypLength + _metaLength];
            _phase = _ftypLength > 0 ? HeaderPhase.ReadFtyp : HeaderPhase.ReadMeta;
        }

        if (_phase == HeaderPhase.ReadFtyp)
        {
            if (!Fetch(_ftypOffset, _ftypLength))
                return OperationStatus.NeedMoreData;
            Input.Buffered[.._ftypLength].CopyTo(_metaBytes.AsSpan(0, _ftypLength));
            _phase = HeaderPhase.ReadMeta;
        }

        if (_phase == HeaderPhase.ReadMeta)
        {
            if (!Fetch(_metaOffset, _metaLength))
                return OperationStatus.NeedMoreData;
            Input.Buffered[.._metaLength].CopyTo(_metaBytes.AsSpan(_ftypLength, _metaLength));

            _items = ItemContainer.Parse(_metaBytes);
            if (HasOverlayOrUnsupportedRoot(_items))
            {
                _phase = HeaderPhase.ReadWholeForFallback;
                Input.Rewind(0);
                return OperationStatus.NeedMoreData;
            }
            _externalGridItems = CollectExternalGridItems(_items);
            _externalGridIndex = 0;
            _phase = HeaderPhase.ResolveExternalGrids;
        }

        if (_phase == HeaderPhase.ResolveExternalGrids)
        {
            while (_externalGridIndex < _externalGridItems!.Count)
            {
                ItemContainer.Item gridItem = _externalGridItems[_externalGridIndex];
                long itemLen = ItemContainer.GetItemLength(gridItem);
                if (itemLen < 8 || itemLen > 64)
                    throw new InvalidDataException("The 'grid' item payload has an invalid size.");
                if (gridItem.Extents.Count != 1)
                {
                    _phase = HeaderPhase.ReadWholeForFallback;
                    Input.Rewind(0);
                    return OperationStatus.NeedMoreData;
                }
                ItemContainer.Extent ext = gridItem.Extents[0];
                if (ext.Offset < 0 || ext.Length < 0 || ext.Offset > length || ext.Length > length - ext.Offset)
                    throw new InvalidDataException("Item extent lies outside the file.");
                if (!Fetch(ext.Offset, (int)ext.Length))
                    return OperationStatus.NeedMoreData;

                int oldLen = _metaBytes!.Length;
                Array.Resize(ref _metaBytes, oldLen + (int)ext.Length);
                Input.Buffered[..(int)ext.Length].CopyTo(_metaBytes.AsSpan(oldLen, (int)ext.Length));
                gridItem.Extents[0] = new ItemContainer.Extent(oldLen, ext.Length);
                _externalGridIndex++;
            }

            _container = AvifContainer.Parse(_metaBytes!, _items!);
            bool needsFirstTile = _container.Overlay is null && _container.Primary.Tiles.Count > 0 &&
                (_container.Primary.CanvasWidth == 0 || _container.Primary.CanvasHeight == 0 ||
                 (_container.NclxColour is null && _container.IccProfile is null && _container.Primary.TileConfigs[0].ConfigObusLength == 0));
            if (needsFirstTile)
                _phase = HeaderPhase.ReadFirstTileSeq;
            else
                return FinishHeader(out info, out width, out height);
        }

        if (_phase == HeaderPhase.ReadFirstTileSeq)
        {
            ItemContainer.Item tile0 = _container!.Primary.Tiles[0];
            if (tile0.ConstructionMethod == 0 && tile0.Extents.Count == 1)
            {
                ItemContainer.Extent ext = tile0.Extents[0];
                if (ext.Offset < 0 || ext.Length <= 0 || ext.Offset > length || ext.Length > length - ext.Offset)
                    throw new InvalidDataException("Invalid AV1 item payload length.");
                int readLen = (int)Math.Min(ext.Length, 4096);
                if (!Fetch(ext.Offset, readLen))
                    return OperationStatus.NeedMoreData;
                _firstTileBytes = Input.Buffered[..readLen].ToArray();
            }
            return FinishHeader(out info, out width, out height);
        }

        throw new InvalidOperationException("Unexpected AVIF row reader header phase.");
    }

    private OperationStatus FinishHeader(out ImageInfo info, out int width, out int height)
    {
        AvifContainer container = _container!;
        byte[] meta = _metaBytes!;

        Av1SequenceHeader? seq = TryReadSequenceHeaderFromMetaOrTile(meta, container, _firstTileBytes);
        if (container.Overlay is null && (container.Primary.CanvasWidth == 0 || container.Primary.CanvasHeight == 0))
        {
            if (seq is null)
                throw new InvalidDataException("AV1 item has no sequence header.");
            container.Primary.CanvasWidth = seq.MaxFrameWidth;
            container.Primary.CanvasHeight = seq.MaxFrameHeight;
        }

        (int displayW, int displayH) = container.DisplaySize();
        ColorEncoding colorEncoding = ColorEncodingOfHeader(container, seq);
        bool hasThumb = AvifMetadata.FindThumbnail(container) is not null;

        if (AvifImageDecoder.HasSdrGainMap(container))
        {
            info = new ImageInfo(displayW, displayH, 3, SampleFormat.Float32)
            {
                Format = ImageFormat.Avif,
                FrameCount = 1,
                ColorEncoding = new ColorEncoding
                {
                    Primaries = colorEncoding.Primaries,
                    Transfer = TransferFunction.Linear,
                    Float = FloatSemantics.DisplayReferred,
                },
                HasThumbnail = hasThumb,
            };
            Input.Rewind(0);
            return Fallback(info, out width, out height);
        }

        int depth = container.BitDepth;
        int channels = container.HasAlpha ? 4 : 3;
        info = new ImageInfo(displayW, displayH, channels, depth > 8 ? SampleFormat.UInt16 : SampleFormat.UInt8)
        {
            Format = ImageFormat.Avif,
            BitDepth = depth,
            FrameCount = 1,
            ColorEncoding = colorEncoding,
            HasThumbnail = hasThumb,
        };

        options?.Validate(displayW, displayH);

        if (colorEncoding.Transfer is TransferFunction.Pq or TransferFunction.Hlg)
            throw new InvalidDataException("HDR PQ/HLG AVIF images cannot be decoded into integer pixel formats via OpenRowReader.");

        bool canStream = container.Overlay is null && container.Primary.Tiles.Count > 1;
        (int Width, int Height)? tileSize = canStream ? container.TileSize(meta, container.Primary) : null;
        (int Width, int Height)? alphaTileSize = null;
        if (canStream && container.Alpha is { Tiles.Count: > 1 } alphaPlan)
        {
            alphaTileSize = container.TileSize(meta, alphaPlan);
            if (alphaTileSize is null)
                canStream = false;
        }
        if (tileSize is null)
            canStream = false;

        int canvasW = container.Primary.CanvasWidth;
        int canvasH = container.Primary.CanvasHeight;
        (int a, int b, int c, int d, int e, int f) = AvifDecoder.ComposeAffine(container.Transforms, canvasW, canvasH);
        AvifPlacement basePlacement = new(a, b, c, d, e, f, displayW, displayH);
        if (!basePlacement.KeepsRows)
            canStream = false;

        if (!canStream)
        {
            Input.Rewind(0);
            return Fallback(info, out width, out height);
        }

        int factor = options?.ScaleDenominator ?? 1;
        PixelRect srcRect = options?.Region is { } reg
            ? (factor > 1 ? BoxDownscaler.GetSourceRect(reg, displayW, displayH, factor) : reg)
            : new PixelRect(0, 0, displayW, displayH);

        AvifPlacement cutPlacement = basePlacement.Cut(srcRect);
        (int x0, int y0, int x1, int y1) = cutPlacement.Preimage(canvasW, canvasH);
        if (x1 - x0 != srcRect.Width || y1 - y0 != srcRect.Height)
        {
            Input.Rewind(0);
            return Fallback(info, out width, out height);
        }

        (width, height) = options?.GetOutputSize(displayW, displayH) ?? (displayW, displayH);

        bool wide = depth > 8;
        bool hasAlpha = container.HasAlpha;
        _nativeFormat = (wide, hasAlpha) switch
        {
            (false, true) => PixelFormat.Rgba32,
            (false, false) => PixelFormat.Rgb24,
            (true, true) => PixelFormat.Rgba64,
            _ => PixelFormat.Rgb48,
        };
        AvifRgbOutput rgbOutput = wide ? AvifRgbOutput.Rgba16 : AvifRgbOutput.Rgba8;
        PixelFormat sourceRgba = wide ? PixelFormat.Rgba64 : PixelFormat.Rgba32;

        _srcX0 = x0;
        _srcY0 = y0;
        _srcY1 = y1;
        _nextCanvasY = y0;
        _scaleFactor = factor;
        _window = new AvifGridRowWindow(container, tileSize!.Value, alphaTileSize, x0, x1, rgbOutput);

        if (factor == 1)
        {
            _directConvertTo = Format == sourceRgba ? null : Format;
        }
        else
        {
            _directConvertTo = _nativeFormat == sourceRgba ? null : _nativeFormat;
            _downscaler = new BoxDownscaler(srcRect.Width, srcRect.Height, channels,
                wide ? SampleFormat.UInt16 : SampleFormat.UInt8, factor);
            if (Format != _nativeFormat)
                _scaledRow = new byte[_downscaler.OutputRowBytes];
        }

        return OperationStatus.Done;
    }

    protected override OperationStatus DecodeRows(ReadOnlySpan<byte> input, bool isFinal, out int consumed,
        Span<byte> destination, int stride, int rowCount, out int rowsWritten)
    {
        consumed = 0;
        rowsWritten = 0;

        AvifGridRowWindow window = _window!;
        if (_scaleFactor == 1)
        {
            while (rowsWritten < rowCount && _nextCanvasY < _srcY1)
            {
                int tileBottom = ((_nextCanvasY / window.PrimaryTileHeight) + 1) * window.PrimaryTileHeight;
                int batchEnd = Math.Min(_srcY1, Math.Min(tileBottom, _nextCanvasY + (rowCount - rowsWritten)));
                OperationStatus ensure = EnsureBandLoaded(_nextCanvasY, batchEnd);
                if (ensure != OperationStatus.Done)
                    return ensure;

                int count = batchEnd - _nextCanvasY;
                window.RenderRows(_nextCanvasY, batchEnd, destination[(rowsWritten * stride)..], stride, _directConvertTo);
                _nextCanvasY = batchEnd;
                rowsWritten += count;
            }
            return OperationStatus.Done;
        }

        BoxDownscaler box = _downscaler!;
        int srcRowBytes = box.SourceRowBytes;
        int maxChunkRows = Math.Max(1, MaxScaleChunkBytes / srcRowBytes);
        while (rowsWritten < rowCount && _nextCanvasY < _srcY1)
        {
            int tileBottom = ((_nextCanvasY / window.PrimaryTileHeight) + 1) * window.PrimaryTileHeight;
            int rowsNeededForTarget = Math.Min(_srcY1 - _nextCanvasY, (rowCount - rowsWritten) * _scaleFactor);
            int chunkRows = Math.Min(tileBottom - _nextCanvasY, Math.Min(rowsNeededForTarget, maxChunkRows));
            int batchEnd = _nextCanvasY + chunkRows;

            OperationStatus ensure = EnsureBandLoaded(_nextCanvasY, batchEnd);
            if (ensure != OperationStatus.Done)
                return ensure;

            int needBytes = chunkRows * srcRowBytes;
            if (_scaleChunk is null || _scaleChunk.Length < needBytes)
                _scaleChunk = new byte[needBytes];

            window.RenderRows(_nextCanvasY, batchEnd, _scaleChunk.AsSpan(0, needBytes), srcRowBytes, _directConvertTo);
            for (int r = 0; r < chunkRows; r++)
            {
                bool ready = box.PushRow(_scaleChunk.AsSpan(r * srcRowBytes, srcRowBytes));
                _nextCanvasY++;
                if (ready)
                {
                    Span<byte> dstRow = destination.Slice(rowsWritten * stride, Width * Format.BytesPerPixel);
                    if (_scaledRow is null)
                    {
                        box.TakeRow(dstRow);
                    }
                    else
                    {
                        box.TakeRow(_scaledRow);
                        PixelConverter.ConvertRow(_scaledRow, _nativeFormat, dstRow, Format, Width);
                    }
                    rowsWritten++;
                    if (rowsWritten == rowCount)
                        return OperationStatus.Done;
                }
            }
        }

        return OperationStatus.Done;
    }

    private OperationStatus EnsureBandLoaded(int y0, int y1)
    {
        AvifGridRowWindow window = _window!;
        (int minP, int maxP) = window.PrimaryRowRange(y0, y1);
        (int minA, int maxA) = window.AlphaRowRange(y0, y1);
        window.ReleaseBefore(minP, Math.Max(0, minA));

        for (int gy = minP; gy <= maxP; gy++)
        {
            if (window.IsPrimaryRowLoaded(gy))
                continue;
            OperationStatus st = FetchAndDecodeRow(isAlpha: false, gy);
            if (st != OperationStatus.Done)
                return st;
        }

        for (int agy = minA; agy <= maxA; agy++)
        {
            if (window.IsAlphaRowLoaded(agy))
                continue;
            OperationStatus st = FetchAndDecodeRow(isAlpha: true, agy);
            if (st != OperationStatus.Done)
                return st;
        }

        return OperationStatus.Done;
    }

    private OperationStatus FetchAndDecodeRow(bool isAlpha, int gy)
    {
        AvifGridRowWindow window = _window!;
        AvifContainer.ImagePlan plan = isAlpha ? _container!.Alpha! : _container!.Primary;
        int colStart = isAlpha ? window.AlphaColStart : window.PrimaryColStart;
        int colEnd = isAlpha ? window.AlphaColEnd : window.PrimaryColEnd;
        int count = colEnd - colStart + 1;

        if (_fetchingRow != gy || _fetchingAlpha != isAlpha)
        {
            _fetchingAlpha = isAlpha;
            _fetchingRow = gy;
            _fetchCol = colStart;
            _fetchExtentIndex = 0;
            _fetchExtentWritten = 0;
            _fetchTileBuf = null;
            _fetchPayloads = new byte[count][];
            _fetchConfigs = new byte[count][];
        }

        long fileLength = Input.Length;
        byte[] meta = _metaBytes!;
        int rowBase = gy * plan.GridColumns;

        while (_fetchCol <= colEnd)
        {
            int idx = rowBase + _fetchCol;
            ItemContainer.Item tile = plan.Tiles[idx];
            if (_fetchTileBuf is null)
            {
                long tileLen = ItemContainer.GetItemLength(tile);
                if (tileLen <= 0 || tileLen > fileLength || tileLen > Array.MaxLength)
                    throw new InvalidDataException("AVIF item payload has invalid size.");
                _fetchTileBuf = new byte[tileLen];
                _fetchExtentIndex = 0;
                _fetchExtentWritten = 0;
            }

            if (tile.ConstructionMethod == 1)
            {
                _container!.Items.Resolve(meta, tile, _fetchTileBuf);
                _fetchExtentIndex = tile.Extents.Count;
            }
            else if (tile.ConstructionMethod == 0)
            {
                while (_fetchExtentIndex < tile.Extents.Count)
                {
                    ItemContainer.Extent ext = tile.Extents[_fetchExtentIndex];
                    if (ext.Offset < 0 || ext.Length < 0 || ext.Offset > fileLength || ext.Length > fileLength - ext.Offset)
                        throw new InvalidDataException("Item extent lies outside the file.");
                    int len = (int)ext.Length;
                    if (len > 0)
                    {
                        if (!Fetch(ext.Offset, len))
                            return OperationStatus.NeedMoreData;
                        Input.Buffered[..len].CopyTo(_fetchTileBuf.AsSpan(_fetchExtentWritten, len));
                        _fetchExtentWritten += len;
                    }
                    _fetchExtentIndex++;
                }
            }
            else
            {
                throw new InvalidDataException($"Unsupported item construction method {tile.ConstructionMethod}.");
            }

            int slot = _fetchCol - colStart;
            _fetchPayloads![slot] = _fetchTileBuf;
            AvifContainer.Av1Config cfg = plan.TileConfigs[idx];
            _fetchConfigs![slot] = cfg.ConfigObusLength > 0
                ? meta.AsSpan(cfg.ConfigObusOffset, cfg.ConfigObusLength).ToArray()
                : [];

            _fetchTileBuf = null;
            _fetchCol++;
        }

        byte[][] payloads = _fetchPayloads!;
        byte[][] configs = _fetchConfigs!;
        _fetchingRow = -1;
        _fetchPayloads = null;
        _fetchConfigs = null;

        if (isAlpha)
            window.DecodeAlphaRow(gy, payloads, configs);
        else
            window.DecodePrimaryRow(gy, payloads, configs);
        return OperationStatus.Done;
    }

    private bool Fetch(long offset, int count)
    {
        if (count == 0)
            return true;
        if (!Input.Seek(offset, count))
            return false;
        return Input.Buffered.Length >= count;
    }

    private static void ThrowAvifDecodeFailure(ReadOnlySpan<byte> data)
    {
        try
        {
            AvifDecoder.ReadInfo(data);
        }
        catch (InvalidDataException ex)
        {
            string reason = ex.Message.StartsWith("AVIF: ", StringComparison.Ordinal) ? ex.Message[6..] : ex.Message;
            throw new InvalidDataException($"The AVIF file cannot be decoded: {reason}", ex);
        }
        throw new InvalidDataException("The AVIF file cannot be decoded: The AVIF header could not be read.");
    }

    private OperationStatus Fallback(ImageInfo info, out int width, out int height)
    {
        options?.Validate(info.Width, info.Height);
        (width, height) = options?.GetOutputSize(info.Width, info.Height) ?? (info.Width, info.Height);
        UseBufferedFallback(AvifImageDecoder.TryDecodeInto, options);
        return OperationStatus.Done;
    }

    private static bool HasOverlayOrUnsupportedRoot(ItemContainer items)
    {
        foreach (ItemContainer.Item item in items.Items)
        {
            if (item.Type == AvifContainer.ItemIovl || item.Type == AvifContainer.ItemTmap)
                return true;
        }
        return false;
    }

    private static List<ItemContainer.Item> CollectExternalGridItems(ItemContainer items)
    {
        List<ItemContainer.Item> result = [];
        foreach (ItemContainer.Item item in items.Items)
        {
            if (item.Type == AvifContainer.ItemGrid && item.ConstructionMethod == 0)
                result.Add(item);
        }
        return result;
    }

    private static Av1SequenceHeader? TryReadSequenceHeaderFromMetaOrTile(byte[] meta, AvifContainer container, byte[]? tile0Bytes)
    {
        if (container.Overlay is not null || container.Primary.Tiles.Count == 0)
            return null;
        AvifContainer.Av1Config cfg = container.Primary.TileConfigs[0];
        if (cfg.ConfigObusLength > 0)
        {
            ReadOnlySpan<byte> cfgSpan = meta.AsSpan(cfg.ConfigObusOffset, cfg.ConfigObusLength);
            foreach (Av1Obu obu in Av1ObuParser.ParseAll(cfgSpan))
            {
                if (obu.Type == Av1Constants.ObuSequenceHeader)
                    return Av1SequenceHeader.Parse(cfgSpan.Slice(obu.PayloadOffset, obu.PayloadLength));
            }
        }
        if (tile0Bytes is not null)
        {
            foreach (Av1Obu obu in Av1ObuParser.ParseAll(tile0Bytes))
            {
                if (obu.Type == Av1Constants.ObuSequenceHeader)
                    return Av1SequenceHeader.Parse(tile0Bytes.AsSpan(obu.PayloadOffset, obu.PayloadLength));
            }
        }
        return null;
    }

    private static ColorEncoding ColorEncodingOfHeader(AvifContainer container, Av1SequenceHeader? seq)
    {
        if (container.NclxColour is { } nclx)
            return ColorEncodingOfCicp(nclx.ColourPrimaries, nclx.TransferCharacteristics);
        if (container.IccProfile is not null)
            return IccPrimaries.Encoding(container.IccProfile) ?? ColorEncoding.AssumedSrgb;
        if (seq is null || (seq.ColorPrimaries == 2 && seq.TransferCharacteristics == 2))
            return ColorEncoding.AssumedSrgb;
        return ColorEncodingOfCicp(seq.ColorPrimaries, seq.TransferCharacteristics);
    }

    private static ColorEncoding ColorEncodingOfCicp(int primaries, int transfer) => new()
    {
        Primaries = (ColorPrimaries)(primaries is >= 0 and <= 255 ? primaries : 2),
        Transfer = (TransferFunction)(transfer is >= 0 and <= 255 ? transfer : 2),
        FullRange = true,
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _window?.Dispose();
            _window = null;
        }
        base.Dispose(disposing);
    }
}
