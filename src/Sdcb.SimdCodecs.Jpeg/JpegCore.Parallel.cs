using System.Buffers;
using System.Runtime.ExceptionServices;

namespace Sdcb.SimdCodecs.Jpeg;

internal ref partial struct JpegCore
{
    /// <summary>
    /// Minimum number of 8×8 blocks in a scan (or streaming batch) before waking worker threads.
    /// Keeps small images on the zero-overhead serial path.
    /// </summary>
    private const int ParallelMinBlocks = 16_384;

    /// <summary>Cap on compressed bytes buffered for one streaming parallel batch (~4 MiB).</summary>
    private const int StreamingParallelMaxBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Read-only snapshot of frame/scan tables and destination pointers shared across worker threads
    /// during a DRI/RST parallel decode. Every array reference stored here is strictly read-only while
    /// parallel workers are running.
    /// </summary>
    private sealed unsafe class ParallelScanContext
    {
        public byte* DataPtr;
        public int DataLen;
        public byte* DestPtr;
        public int DestLen;
        public int Stride;
        public int DestY0;

        public required JpegHuffman[] HuffDc;
        public required JpegHuffman[] HuffAc;
        public required ushort[][] Dequant;
        public required int[] Order;

        public int ImgX, ImgY, ImgN;
        public int ImgHMax, ImgVMax, ImgMcuX, ImgMcuY, ImgMcuW, ImgMcuH;
        public int ScanN, RestartInterval, Scale, OutX, OutY;
        public JpegPixelFormat Format;
        public int OutBpp;
        public int WinX0, WinY0, WinW, WinY1;
        public bool IsRgb, Chroma16, LumaOnly, NeedsPackScratch, NeedsWinScratch;
        public int FourTransform;
        public CancellationToken CancellationToken;

        public required CompSnapshot[] Comps;
        public required int[] IntervalOffsets;
        public int RowsPerInterval;
        public int IntervalsPerRow;
        public int BaseIntervalIndex;
        public bool HasVerticalResample;
    }

    private struct CompSnapshot
    {
        public int Id, H, V, Tq, Hd, Ha;
        public JpegHuffman? DcTable, AcTable;
        public ushort[]? Dequant;
        public int[] ZigQ;
        public int X, Y, W2, H2, RowsPerMcu, RingRows;
        public int Hs, Vs, YStep, YPos, WLores, YsScaled, ResampleKind;
    }

    /// <summary>Worker-thread constructor sharing the read-only header/tables from <paramref name="ctx"/>.</summary>
    private unsafe JpegCore(ParallelScanContext ctx, int bandWinY0, int bandWinY1)
    {
        _data = new ReadOnlySpan<byte>(ctx.DataPtr, ctx.DataLen);
        _scale = ctx.Scale;
        _blockSize = 8 / ctx.Scale;
        _state = DecoderState.Rent();
        _order = _state.Order;
        Array.Copy(ctx.Order, _order, 4);
        // Share the read-only Huffman and quantisation tables; _state keeps its own untouched arrays for reuse.
        _huffDc = ctx.HuffDc;
        _huffAc = ctx.HuffAc;
        _dequant = ctx.Dequant;
        _comp = _state.Comp;

        ImgX = ctx.ImgX;
        ImgY = ctx.ImgY;
        ImgN = ctx.ImgN;
        _imgHMax = ctx.ImgHMax;
        _imgVMax = ctx.ImgVMax;
        _imgMcuX = ctx.ImgMcuX;
        _imgMcuY = ctx.ImgMcuY;
        _imgMcuW = ctx.ImgMcuW;
        _imgMcuH = ctx.ImgMcuH;
        _scanN = ctx.ScanN;
        _restartInterval = ctx.RestartInterval;
        OutX = ctx.OutX;
        OutY = ctx.OutY;

        _format = ctx.Format;
        _outBpp = ctx.OutBpp;
        _isRgb = ctx.IsRgb;
        _chroma16 = ctx.Chroma16;
        _fourTransform = ctx.FourTransform;
        _lumaOnly = ctx.LumaOnly;

        _hasWindow = true;
        _winX0 = ctx.WinX0;
        _winW = ctx.WinW;
        _winY0 = bandWinY0;
        _winY1 = bandWinY1;
        _dest = new Span<byte>(ctx.DestPtr, ctx.DestLen);
        _stride = ctx.Stride;
        _destY0 = ctx.DestY0;
        _emitLimit = bandWinY1;
        _outRow = 0;
        _mode = DecodeMode.Streaming;
        CancellationToken = ctx.CancellationToken;

        if (ctx.NeedsPackScratch)
            _packScratch = ArrayPool<byte>.Shared.Rent(OutX * 4);
        if (ctx.NeedsWinScratch)
            _winScratch = ArrayPool<byte>.Shared.Rent(OutX * _outBpp);

        for (int k = 0; k < ImgN; ++k)
        {
            CompSnapshot src = ctx.Comps[k];
            Component c = _comp[k];
            c.Id = src.Id;
            c.H = src.H;
            c.V = src.V;
            c.Tq = src.Tq;
            c.Hd = src.Hd;
            c.Ha = src.Ha;
            c.DcTable = src.DcTable;
            c.AcTable = src.AcTable;
            c.Dequant = src.Dequant;
            Array.Copy(src.ZigQ, c.ZigQ, c.ZigQ.Length);
            c.X = src.X;
            c.Y = src.Y;
            c.W2 = src.W2;
            c.H2 = src.H2;
            c.RowsPerMcu = src.RowsPerMcu;
            c.RingRows = src.RingRows;
            c.Hs = src.Hs;
            c.Vs = src.Vs;
            c.YStep = src.YStep;
            c.YPos = src.YPos;
            c.WLores = src.WLores;
            c.YsScaled = src.YsScaled;
            c.ResampleKind = src.ResampleKind;
            c.Line0 = 0;
            c.Line1 = 0;
            c.RowsAvail = 0;

            int ringLen = checked(c.RingRows * c.W2);
            c.Ring = ArrayPool<byte>.Shared.Rent(ringLen);
            c.Ring.AsSpan(0, ringLen).Clear();
            if (c.ResampleKind != JpegResample.OneToOne)
            {
                if (_chroma16 && k is 1 or 2)
                    c.LineBuf16 = ArrayPool<ushort>.Shared.Rent(OutX + 15);
                else
                    c.LineBuf = ArrayPool<byte>.Shared.Rent(OutX + 15);
            }
        }
    }

    /// <summary>
    /// True when this scan's restart interval aligns with MCU rows and the machine has multiple cores.
    /// </summary>
    private readonly bool TryGetParallelRowGeometry(out int rowsPerInterval, out int intervalsPerRow, out int blocksPerMcuRow)
    {
        rowsPerInterval = 0;
        intervalsPerRow = 0;
        blocksPerMcuRow = 0;

        if (_restartInterval <= 0 || Environment.ProcessorCount <= 1 ||
            BlockHook is not null || Ablation != JpegAblation.None || CapturePlanes)
        {
            return false;
        }

        int mcusPerRow;
        if (_scanN == 1)
        {
            Component c = _comp[_order[0]];
            int w = (c.X + 7) >> 3;
            int h = (c.Y + 7) >> 3;
            if (w <= 0 || h <= 0 || h % c.V != 0)
                return false;
            mcusPerRow = w * c.V;
            blocksPerMcuRow = mcusPerRow;
        }
        else
        {
            if (_imgMcuX <= 0 || _imgMcuY <= 0)
                return false;
            mcusPerRow = _imgMcuX;
            int blocksPerMcu = 0;
            for (int k = 0; k < _scanN; ++k)
            {
                Component c = _comp[_order[k]];
                blocksPerMcu += c.H * c.V;
            }

            blocksPerMcuRow = mcusPerRow * blocksPerMcu;
        }

        if (_restartInterval % mcusPerRow == 0)
        {
            rowsPerInterval = _restartInterval / mcusPerRow;
            intervalsPerRow = 1;
            return true;
        }

        if (mcusPerRow % _restartInterval == 0)
        {
            rowsPerInterval = 1;
            intervalsPerRow = mcusPerRow / _restartInterval;
            return true;
        }

        return false;
    }

    private readonly bool HasVerticalResample()
    {
        for (int k = 0; k < ImgN; ++k)
        {
            if (_comp[k].Vs > 1)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Attempts to decode the whole streaming baseline scan in parallel across CPU cores using its
    /// <c>DRI</c> restart markers. Returns <c>false</c> (without advancing <see cref="_pos"/>) whenever
    /// the scan is small, lacks a complete in-order <c>RST0..RST7</c> sequence, or cannot be split cleanly.
    /// </summary>
    private unsafe bool TryDecodeStreamingScanParallel()
    {
        if (!TryGetParallelRowGeometry(out int rowsPerInterval, out int intervalsPerRow, out int blocksPerMcuRow))
            return false;

        int outMcuH = _imgVMax * _blockSize;
        int mcuY0 = _hasWindow ? _winY0 / outMcuH : 0;
        int mcuY1 = _hasWindow ? Math.Min(_imgMcuY, (_winY1 + outMcuH - 1) / outMcuH) : _imgMcuY;
        int activeMcuRows = mcuY1 - mcuY0;
        if (activeMcuRows < 2 * rowsPerInterval || (long)activeMcuRows * blocksPerMcuRow < ParallelMinBlocks)
            return false;

        long totalIntervalsLong = rowsPerInterval > 1
            ? ((long)_imgMcuY + rowsPerInterval - 1) / rowsPerInterval
            : (long)_imgMcuY * intervalsPerRow;
        if (totalIntervalsLong < 2 || totalIntervalsLong > 1_000_000)
            return false;
        int expectedIntervals = (int)totalIntervalsLong;

        int[] offsets = ArrayPool<int>.Shared.Rent(expectedIntervals + 1);
        try
        {
            if (!ScanAllRestartIntervals(_data, _pos, expectedIntervals, offsets, out int scanEndPos))
                return false;

            bool hasVResample = HasVerticalResample();
            int unitRows = rowsPerInterval;
            int totalUnits = (mcuY1 - mcuY0 + unitRows - 1) / unitRows;
            int workerCount = Math.Min(Environment.ProcessorCount, totalUnits);
            if (workerCount < 2)
                return false;

            ParallelScanContext ctx = BuildParallelContext(offsets, rowsPerInterval, intervalsPerRow, baseIntervalIndex: 0, hasVResample);
            fixed (byte* dataPtr = _data, destPtr = _dest)
            {
                ctx.DataPtr = dataPtr;
                ctx.DataLen = _data.Length;
                ctx.DestPtr = destPtr;
                ctx.DestLen = _dest.Length;

                RunParallelBands(ctx, mcuY0, mcuY1, workerCount);
            }

            // Advance the main core's state to the end of the scan so DecodeScans processes EOI / trailing markers identically.
            _pos = scanEndPos;
            _bitBuf = 0;
            _bitCnt = 0;
            _marker = 0xff;
            _nomore = false;
            _outRow = OutY;
            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(offsets);
        }
    }

    /// <summary>
    /// Attempts to decode a batch of consecutive MCU rows in parallel during <see cref="StreamRows"/>.
    /// Requires no vertical resampling (so each MCU row is self-contained without history from prior consumed bytes).
    /// Returns <c>true</c> if a parallel batch was decoded, or <c>false</c> to let the caller either request more input
    /// (<paramref name="needMoreData"/> = <c>true</c>) or fall back to single-row sequential decoding.
    /// </summary>
    private unsafe bool TryStreamParallelBatch(int target, bool isFinal, out bool needMoreData)
    {
        needMoreData = false;
        if (_sZeroFill || _sRowBytes <= 0 || HasVerticalResample())
            return false;
        if (!TryGetParallelRowGeometry(out int rowsPerInterval, out int intervalsPerRow, out int blocksPerMcuRow))
            return false;

        int outMcuH = _imgVMax * _blockSize;
        if (_outRow != _sNextMcu * outMcuH)
            return false;
        int rowsWanted = target - _outRow;
        // Leave the last MCU row to the sequential path so tail markers / EOI are validated identically.
        // Floor to whole MCU rows so every decoded row fits inside the caller's destination band with nothing left pending in the ring.
        int maxMcuAvail = (_imgMcuY - 1) - _sNextMcu;
        int mcuNeeded = Math.Min(rowsWanted / outMcuH, maxMcuAvail);
        int maxByMem = Math.Max(rowsPerInterval * 2, StreamingParallelMaxBytes / Math.Max(1, _sRowBytes));
        int batchMcuRows = Math.Min(mcuNeeded, maxByMem);
        batchMcuRows = (batchMcuRows / rowsPerInterval) * rowsPerInterval;

        int minBatchMcuRows = Math.Max(4, 2 * rowsPerInterval);
        if (batchMcuRows < minBatchMcuRows || (long)batchMcuRows * blocksPerMcuRow < ParallelMinBlocks)
            return false;

        // Current MCU row must start on a restart-interval boundary (always true when _sNextMcu is a multiple of rowsPerInterval).
        if (_sNextMcu % rowsPerInterval != 0)
            return false;

        int baseInterval = rowsPerInterval > 1
            ? _sNextMcu / rowsPerInterval
            : _sNextMcu * intervalsPerRow;

        // Ensure we are at a clean interval boundary in the bitstream (Reset() was called at the end of the previous interval).
        if (_todo != _restartInterval || _bitCnt != 0 || _nomore)
            return false;

        int batchIntervals = rowsPerInterval > 1
            ? batchMcuRows / rowsPerInterval
            : batchMcuRows * intervalsPerRow;

        long wantBytes = Math.Min((long)StreamingParallelMaxBytes, (long)batchMcuRows * _sRowBytes + (long)batchMcuRows * (_sRowBytes >> 2) + _sRowBytes);
        int availBytes = _data.Length - _pos;
        if (!isFinal && availBytes < wantBytes)
        {
            needMoreData = true;
            return false;
        }

        int[] offsets = ArrayPool<int>.Shared.Rent(batchIntervals + 1);
        try
        {
            int foundIntervals = ScanRestartPrefix(_data, _pos, batchIntervals, baseInterval & 7, offsets, out bool hitNonRstMarker);
            int completeMcuRows = rowsPerInterval > 1
                ? foundIntervals * rowsPerInterval
                : (foundIntervals / intervalsPerRow);
            if (completeMcuRows < minBatchMcuRows || (long)completeMcuRows * blocksPerMcuRow < ParallelMinBlocks)
            {
                // Upcoming rows may be denser than _sRowBytes (e.g. sky followed by detailed texture):
                // keep buffering up to StreamingParallelMaxBytes before falling back to serial.
                if (!isFinal && !hitNonRstMarker && availBytes < StreamingParallelMaxBytes)
                {
                    needMoreData = true;
                }

                return false;
            }

            int usedIntervals = rowsPerInterval > 1
                ? completeMcuRows / rowsPerInterval
                : completeMcuRows * intervalsPerRow;
            int workerCount = Math.Min(Environment.ProcessorCount, completeMcuRows / rowsPerInterval);
            if (workerCount < 2)
                return false;

            int mStart = _sNextMcu;
            int mEnd = mStart + completeMcuRows;
            ParallelScanContext ctx = BuildParallelContext(offsets, rowsPerInterval, intervalsPerRow, baseInterval, hasVerticalResample: false);
            ctx.WinY1 = mEnd * outMcuH;
            fixed (byte* dataPtr = _data, destPtr = _dest)
            {
                ctx.DataPtr = dataPtr;
                ctx.DataLen = _data.Length;
                ctx.DestPtr = destPtr;
                ctx.DestLen = _dest.Length;

                RunParallelBands(ctx, mStart, mEnd, workerCount);
            }

            // Advance the streaming core to the exact state right after mEnd - 1 (and after its RST marker).
            int consumedBytes = offsets[usedIntervals] - _pos;
            _pos = offsets[usedIntervals];
            Reset();
            _sMinInput = 0;
            _sRowBytes = Math.Max(1, consumedBytes / completeMcuRows);
            _sNextMcu = mEnd;
            _outRow = mEnd * outMcuH;
            for (int k = 0; k < ImgN; ++k)
            {
                Component c = _comp[k];
                c.RowsAvail = mEnd * c.RowsPerMcu;
                // No vertical resampling (c.Vs == 1), so plane row index equals output row index.
                c.Line0 = _outRow;
                c.Line1 = _outRow;
            }

            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(offsets);
        }
    }

    private readonly ParallelScanContext BuildParallelContext(int[] offsets, int rowsPerInterval, int intervalsPerRow,
        int baseIntervalIndex, bool hasVerticalResample)
    {
        CompSnapshot[] comps = new CompSnapshot[ImgN];
        for (int k = 0; k < ImgN; ++k)
        {
            Component c = _comp[k];
            comps[k] = new CompSnapshot
            {
                Id = c.Id,
                H = c.H,
                V = c.V,
                Tq = c.Tq,
                Hd = c.Hd,
                Ha = c.Ha,
                DcTable = c.DcTable,
                AcTable = c.AcTable,
                Dequant = c.Dequant,
                ZigQ = c.ZigQ,
                X = c.X,
                Y = c.Y,
                W2 = c.W2,
                H2 = c.H2,
                RowsPerMcu = c.RowsPerMcu,
                RingRows = c.RingRows,
                Hs = c.Hs,
                Vs = c.Vs,
                // Fresh initial resampling state (matches PrepareOutput) so workers advance cleanly from row 0.
                YStep = c.Vs >> 1,
                YPos = 0,
                WLores = c.WLores,
                YsScaled = c.YsScaled,
                ResampleKind = c.ResampleKind,
            };
        }

        int[] orderCopy = new int[4];
        Array.Copy(_order, orderCopy, 4);

        return new ParallelScanContext
        {
            Stride = _stride,
            DestY0 = _destY0,
            HuffDc = _huffDc,
            HuffAc = _huffAc,
            Dequant = _dequant,
            Order = orderCopy,
            ImgX = ImgX,
            ImgY = ImgY,
            ImgN = ImgN,
            ImgHMax = _imgHMax,
            ImgVMax = _imgVMax,
            ImgMcuX = _imgMcuX,
            ImgMcuY = _imgMcuY,
            ImgMcuW = _imgMcuW,
            ImgMcuH = _imgMcuH,
            ScanN = _scanN,
            RestartInterval = _restartInterval,
            Scale = _scale,
            OutX = OutX,
            OutY = OutY,
            Format = _format,
            OutBpp = _outBpp,
            WinX0 = _winX0,
            WinY0 = _winY0,
            WinW = _winW,
            WinY1 = _winY1,
            IsRgb = _isRgb,
            Chroma16 = _chroma16,
            LumaOnly = _lumaOnly,
            NeedsPackScratch = _packScratch is not null,
            NeedsWinScratch = _winScratch is not null,
            FourTransform = _fourTransform,
            CancellationToken = CancellationToken,
            Comps = comps,
            IntervalOffsets = offsets,
            RowsPerInterval = rowsPerInterval,
            IntervalsPerRow = intervalsPerRow,
            BaseIntervalIndex = baseIntervalIndex,
            HasVerticalResample = hasVerticalResample,
        };
    }

    private static void RunParallelBands(ParallelScanContext ctx, int mcuY0, int mcuY1, int workerCount)
    {
        int unitRows = ctx.RowsPerInterval;
        int totalUnits = (mcuY1 - mcuY0 + unitRows - 1) / unitRows;
        ParallelOptions parallelOptions = new()
        {
            MaxDegreeOfParallelism = workerCount,
            CancellationToken = ctx.CancellationToken,
        };

        try
        {
            Parallel.For(0, workerCount, parallelOptions, workerIndex =>
            {
                int u0 = (int)((long)workerIndex * totalUnits / workerCount);
                int u1 = (int)((long)(workerIndex + 1) * totalUnits / workerCount);
                if (u0 >= u1)
                    return;

                int mStart = mcuY0 + u0 * unitRows;
                int mEnd = Math.Min(mcuY1, mcuY0 + u1 * unitRows);
                DecodeParallelBand(ctx, mStart, mEnd);
            });
        }
        catch (AggregateException ex)
        {
            // Unwrap so callers observe InvalidDataException / OperationCanceledException directly, just like serial decode.
            Exception inner = ex.Flatten().InnerExceptions[0];
            ExceptionDispatchInfo.Capture(inner).Throw();
        }
    }

    private static void DecodeParallelBand(ParallelScanContext ctx, int mStart, int mEnd)
    {
        int outMcuH = ctx.ImgVMax * (8 / ctx.Scale);
        int bandWinY0 = Math.Max(ctx.WinY0, mStart * outMcuH);
        int bandWinY1 = Math.Min(ctx.WinY1, mEnd * outMcuH);
        if (bandWinY0 >= bandWinY1)
            return;

        // With vertical resampling (e.g. 4:2:0), rows at the band boundaries need 1 neighbour MCU row above and below.
        int mDecodeStart = ctx.HasVerticalResample ? Math.Max(0, mStart - ctx.RowsPerInterval) : mStart;
        int mDecodeEnd = ctx.HasVerticalResample ? Math.Min(ctx.ImgMcuY, mEnd + 1) : mEnd;
        int startInterval = ctx.RowsPerInterval > 1
            ? mDecodeStart / ctx.RowsPerInterval
            : mDecodeStart * ctx.IntervalsPerRow;

        JpegCore worker = new(ctx, bandWinY0, bandWinY1);
        try
        {
            if (mDecodeStart > 0)
            {
                for (int k = 0; k < worker.ImgN; ++k)
                    worker._comp[k].RowsAvail = mDecodeStart * worker._comp[k].RowsPerMcu;
                worker.EmitRows();
            }

            worker._pos = ctx.IntervalOffsets[startInterval - ctx.BaseIntervalIndex];
            worker.Reset();

            Span<short> data = stackalloc short[64];
            Span<int> blockComp = stackalloc int[MaxBlocksPerMcu];
            Span<int> blockDx = stackalloc int[MaxBlocksPerMcu];
            Span<int> blockDy = stackalloc int[MaxBlocksPerMcu];
            int blocks = worker.BlockOrder(blockComp, blockDx, blockDy);

            for (int m = mDecodeStart; m < mDecodeEnd; ++m)
            {
                if (worker.DecodeStreamingRow(m, data, blockComp.Slice(0, blocks), blockDx.Slice(0, blocks), blockDy.Slice(0, blocks)))
                {
                    worker.CommitMcuRow(m);
                    for (int zm = m + 1; zm < mDecodeEnd && worker._outRow < bandWinY1; ++zm)
                    {
                        for (int k = 0; k < worker.ImgN; ++k)
                        {
                            Component c = worker._comp[k];
                            c.Ring.AsSpan(RingOffset(c, zm * c.RowsPerMcu), c.RowsPerMcu * c.W2).Clear();
                        }

                        worker.CommitMcuRow(zm);
                    }

                    break;
                }

                worker.CommitMcuRow(m);
            }
        }
        finally
        {
            worker.ReturnBuffers();
        }
    }

    /// <summary>
    /// Scans the entire entropy-coded scan from <paramref name="startPos"/> using vectorized <c>IndexOf(0xFF)</c>,
    /// recording the start byte offset of every restart interval in <paramref name="offsets"/>.
    /// Returns <c>true</c> only when all <paramref name="expectedIntervals"/> − 1 <c>RST0..RST7</c> markers appear
    /// in exact cyclic order with no unexpected markers in between.
    /// </summary>
    private static bool ScanAllRestartIntervals(ReadOnlySpan<byte> data, int startPos, int expectedIntervals,
        int[] offsets, out int scanEndPos)
    {
        offsets[0] = startPos;
        scanEndPos = data.Length;
        int found = 0;
        int pos = startPos;

        while (pos < data.Length)
        {
            int idx = data.Slice(pos).IndexOf((byte)0xFF);
            if (idx < 0)
                return found == expectedIntervals - 1;

            int markerStart = pos + idx;
            pos = markerStart + 1;
            if (pos >= data.Length)
                return false;

            byte m = data[pos];
            if (m == 0x00)
            {
                pos++;
                continue;
            }

            while (m == 0xFF)
            {
                pos++;
                if (pos >= data.Length)
                    return false;
                m = data[pos];
                if (m == 0x00)
                    return false;
            }

            if (m >= 0xD0 && m <= 0xD7)
            {
                if ((m & 7) != (found & 7))
                    return false;
                found++;
                if (found >= expectedIntervals)
                    return false;
                offsets[found] = pos + 1;
                pos++;
                continue;
            }

            // Reached a non-RST marker (EOI, next scan, etc.).
            if (found != expectedIntervals - 1)
                return false;
            offsets[expectedIntervals] = markerStart;
            scanEndPos = markerStart;
            return true;
        }

        return found == expectedIntervals - 1;
    }

    /// <summary>
    /// Scans up to <paramref name="maxIntervals"/> consecutive in-order <c>RST</c> markers from
    /// <paramref name="startPos"/> inside a streaming buffer window. Returns the number of complete intervals found
    /// (each terminated by its expected <c>RST</c> marker); <c>offsets[n]</c> is the byte right after the <c>n</c>-th
    /// <c>RST</c> marker.
    /// </summary>
    private static int ScanRestartPrefix(ReadOnlySpan<byte> data, int startPos, int maxIntervals,
        int firstRstMod8, int[] offsets, out bool hitNonRstMarker)
    {
        hitNonRstMarker = false;
        offsets[0] = startPos;
        int found = 0;
        int pos = startPos;

        while (found < maxIntervals && pos < data.Length)
        {
            int idx = data.Slice(pos).IndexOf((byte)0xFF);
            if (idx < 0)
                break;

            pos += idx + 1;
            if (pos >= data.Length)
                break;

            byte m = data[pos];
            if (m == 0x00)
            {
                pos++;
                continue;
            }

            while (m == 0xFF)
            {
                pos++;
                if (pos >= data.Length)
                    return found;
                m = data[pos];
                if (m == 0x00)
                {
                    hitNonRstMarker = true;
                    return 0;
                }
            }

            if (m >= 0xD0 && m <= 0xD7)
            {
                if ((m & 7) != ((firstRstMod8 + found) & 7))
                {
                    hitNonRstMarker = true;
                    return 0;
                }

                found++;
                offsets[found] = pos + 1;
                pos++;
                continue;
            }

            // Hit a non-RST marker before filling the batch: stop here and return the complete intervals seen so far.
            hitNonRstMarker = true;
            break;
        }

        return found;
    }
}
