using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// AV1 deblocking loop filter (§7.14).
/// Vertical edges first, then horizontal edges, across all planes.
/// </summary>
internal static partial class Av1LoopFilter
{
    /// <summary>
    /// What the edge decisions of one frame need, worked out once: the filter level of a block when it depends only on
    /// its segment, reference frame and mode (no delta LF), and the limits of §7.14.4 per level.
    /// </summary>
    private sealed class FrameLevels
    {
        /// <summary>Level by [lfIdx][segment * 16 + ref * 2 + modeType] (ref 0 for intra), when <see cref="Table"/>.</summary>
        internal readonly byte[][] Levels = new byte[4][];
        internal readonly bool Table;
        /// <summary>limit | blimit &lt;&lt; 8 | thresh &lt;&lt; 16 per level.</summary>
        internal readonly int[] Limits = new int[64];

        internal FrameLevels(Av1FrameHeader fh)
        {
            Table = !fh.DeltaLfPresent;
            if (Table)
            {
                for (int lfIdx = 0; lfIdx < 4; lfIdx++)
                {
                    var t = new byte[Av1Constants.MaxSegments * 16];
                    for (int seg = 0; seg < Av1Constants.MaxSegments; seg++)
                        for (int r = 0; r < 8; r++)
                            for (int m = 0; m < 2; m++)
                                t[seg * 16 + r * 2 + m] = (byte)Level(fh, lfIdx, seg, 0, r == 0 ? Av1Constants.IntraFrame : r, m);
                    Levels[lfIdx] = t;
                }
            }
            int shift = fh.LoopFilterSharpness > 4 ? 2 : fh.LoopFilterSharpness > 0 ? 1 : 0;
            for (int lvl = 1; lvl < 64; lvl++)
            {
                int limit = fh.LoopFilterSharpness > 0
                    ? Av1Constants.Clip3(1, 9 - fh.LoopFilterSharpness, lvl >> shift)
                    : Math.Max(1, lvl >> shift);
                int blimit = 2 * (lvl + 2) + limit;
                Limits[lvl] = limit | blimit << 8 | (lvl >> 4) << 16;
            }
        }
    }

    internal static void Apply(Av1SequenceHeader seq, Av1FrameHeader fh, Av1Picture pic, Av1FrameState st)
    {
        if (fh.CodedLossless || fh.AllowIntrabc)
            return;
        if (fh.LoopFilterLevel[0] == 0 && fh.LoopFilterLevel[1] == 0)
            return;

        var levels = new FrameLevels(fh);
        if (pic.BytePlanes)
            ApplyPlanes<byte>(seq, fh, pic, st, levels);
        else
            ApplyPlanes<ushort>(seq, fh, pic, st, levels);
    }

    /// <summary>The two passes over every plane, on samples of type <typeparamref name="T"/> (byte or ushort).</summary>
    private static void ApplyPlanes<T>(Av1SequenceHeader seq, Av1FrameHeader fh, Av1Picture pic, Av1FrameState st, FrameLevels levels)
        where T : unmanaged
    {
        int miRows = fh.MiRows;
        int miCols = fh.MiCols;

        for (int plane = 0; plane < seq.NumPlanes; plane++)
        {
            if (plane > 0 && fh.LoopFilterLevel[1 + plane] == 0)
                continue;

            var e = new PlaneEdges<T>(seq, fh, pic, st, levels, plane);

            // Pass 0: vertical edges (rows are independent — each row band writes only horizontal samples on its rows).
            int rowStep = 1 << e.SubY;
            int rowCount = (miRows + rowStep - 1) / rowStep;
            if (rowCount >= 32)
            {
                Parallel.For(0, rowCount, AvifDiagnostics.ParallelOptions, rowIdx => e.VerticalRow(rowIdx * rowStep));
            }
            else
            {
                for (int row = 0; row < miRows; row += rowStep)
                    e.VerticalRow(row);
            }

            // Pass 1: horizontal edges (columns are independent — each column writes only vertical samples on its columns).
            // Bands of BandUnits 4-sample columns, each walked row by row, so the edges of one row share cache lines.
            int bandCols = BandUnits << e.SubX;
            int bandCount = (miCols + bandCols - 1) / bandCols;
            if (bandCount >= 2)
            {
                Parallel.For(0, bandCount, AvifDiagnostics.ParallelOptions, band => e.HorizontalBand(band * bandCols));
            }
            else
            {
                e.HorizontalBand(0);
            }
        }
    }

    /// <summary>
    /// The edges of one plane (§7.14.2). Transform blocks tile each row and column and sit at multiples of their own
    /// size, so the next transform edge after one at x is at x + its width: the loops step from edge to edge instead
    /// of visiting every 4x4 unit and rejecting the ones inside a transform block, which is the same set of edges.
    /// </summary>
    private const int BandUnits = 16;

    private sealed class PlaneEdges<T> where T : unmanaged
    {
        private readonly Av1FrameHeader _fh;
        private readonly Av1FrameState _st;
        private readonly FrameLevels _levels;
        private readonly T[] _buf;
        private readonly byte[] _lfTx;
        private readonly int _stride, _lfCols, _bitDepth, _plane, _miRows, _miCols, _maxFilter;
        internal readonly int SubX, SubY;
        private readonly byte[] _blockW = new byte[Av1Constants.BlockSizes];
        private readonly byte[] _blockH = new byte[Av1Constants.BlockSizes];

        internal PlaneEdges(Av1SequenceHeader seq, Av1FrameHeader fh, Av1Picture pic, Av1FrameState st, FrameLevels levels, int plane)
        {
            _fh = fh;
            _st = st;
            _levels = levels;
            _plane = plane;
            SubX = plane == 0 ? 0 : seq.SubsamplingX;
            SubY = plane == 0 ? 0 : seq.SubsamplingY;
            _buf = pic.PlanesOf<T>()[plane];
            _stride = pic.PlaneStrides[plane];
            _lfTx = st.LoopfilterTxSizes[plane];
            _lfCols = st.LfTxCols[plane];
            _bitDepth = seq.BitDepth;
            _miRows = fh.MiRows;
            _miCols = fh.MiCols;
            _maxFilter = plane == 0 ? 16 : 8;
            // The plane block's dimensions (those of get_plane_residual_size wherever it is defined; sizes it leaves
            // undefined cannot occur at that subsampling).
            for (int bs = 0; bs < Av1Constants.BlockSizes; bs++)
            {
                _blockW[bs] = (byte)Math.Max(4, Av1Constants.BlockWidth[bs] >> SubX);
                _blockH[bs] = (byte)Math.Max(4, Av1Constants.BlockHeight[bs] >> SubY);
            }
        }

        private int Level(int idx, int pass)
        {
            if (!_levels.Table)
                return GetFilterLevel(_fh, _st, idx / _miCols, idx % _miCols, _plane, pass);
            int lfIdx = _plane == 0 ? pass : _plane + 1;
            int r = _st.RefFrames[idx * 2];
            int key;
            if (r <= Av1Constants.IntraFrame)
            {
                key = 0;
            }
            else
            {
                int mode = _st.YModes[idx];
                key = r * 2 + ((mode >= Av1Constants.NearestMv && mode != Av1Constants.GlobalMv && mode != Av1Constants.GlobalGlobalMv) ? 1 : 0);
            }
            return _levels.Levels[lfIdx][_st.SegmentIds[idx] * 16 + key];
        }

        internal void VerticalRow(int row)
        {
            int y = row * 4;
            if (y >= _fh.FrameHeight) return;

            int adjRow = row | SubY;
            int yP = y >> SubY;
            int txBase = (adjRow >> SubY) * _lfCols;
            int miBase = adjRow * _miCols;
            int frameW = _fh.FrameWidth;
            byte[] lfTx = _lfTx;

            int col = 0;
            while (col < _miCols)
            {
                int x = col * 4;
                if (x >= frameW) break;
                int adjCol = col | SubX;
                int txCol = adjCol >> SubX;
                int txSz = lfTx[txBase + txCol];
                int txW = Av1Constants.TxWidth[txSz];
                col += (txW >> 2) << SubX;
                if (x == 0) continue;

                int xP = x >> SubX;
                int adjIdx = miBase + adjCol;
                bool isBlockEdge = (xP & (_blockW[_st.MiSizes[adjIdx]] - 1)) == 0;
                if (!isBlockEdge && _st.Skips[adjIdx] != 0 && _st.RefFrames[adjIdx * 2] > Av1Constants.IntraFrame)
                    continue;

                int prevTxSz = lfTx[txBase + txCol - 1];
                int filterSize = Math.Min(_maxFilter, Math.Min(Av1Constants.TxWidth[prevTxSz], txW));

                int lvl = Level(adjIdx, 0);
                if (lvl == 0)
                    lvl = Level(adjIdx - (1 << SubX), 0);
                if (lvl == 0)
                    continue;

                int lim = _levels.Limits[lvl];
                FilterEdge(_buf, _stride, _bitDepth, _plane, xP, yP, lim & 0xFF, (lim >> 8) & 0xFF, lim >> 16, 1, 0, filterSize);
            }
        }

        /// <summary>
        /// The horizontal edges of up to <see cref="BandUnits"/> adjacent 4-sample columns starting at MI column
        /// <paramref name="col0"/>, in raster order (each column's edges top to bottom, as §7.14.2 orders them).
        /// </summary>
        [System.Runtime.CompilerServices.SkipLocalsInit] // nextRow is written for every column before it is read
        internal void HorizontalBand(int col0)
        {
            int colStep = 1 << SubX;
            int frameW = _fh.FrameWidth;
            int units = 0;
            while (units < BandUnits && col0 + units * colStep < _miCols && (col0 + units * colStep) * 4 < frameW)
                units++;
            if (units == 0) return;

            // Row (in MI units) of each column's next transform edge.
            Span<int> nextRow = stackalloc int[BandUnits];
            nextRow[..units].Clear();
            int frameH = _fh.FrameHeight;
            byte[] lfTx = _lfTx;
            int lfCols = _lfCols;
            int rowStep = 1 << SubY;

            for (int row = 0; row < _miRows; row += rowStep)
            {
                int y = row * 4;
                if (y >= frameH) break;
                int adjRow = row | SubY;
                int txRow = adjRow >> SubY;
                int yP = y >> SubY;
                int miBase = adjRow * _miCols;

                for (int u = 0; u < units; u++)
                {
                    if (nextRow[u] != row) continue;
                    int col = col0 + u * colStep;
                    int adjCol = col | SubX;
                    int txCol = adjCol >> SubX;
                    int txSz = lfTx[txRow * lfCols + txCol];
                    int txH = Av1Constants.TxHeight[txSz];
                    nextRow[u] = row + ((txH >> 2) << SubY);
                    if (y == 0) continue;

                    int adjIdx = miBase + adjCol;
                    bool isBlockEdge = (yP & (_blockH[_st.MiSizes[adjIdx]] - 1)) == 0;
                    if (!isBlockEdge && _st.Skips[adjIdx] != 0 && _st.RefFrames[adjIdx * 2] > Av1Constants.IntraFrame)
                        continue;

                    int prevTxSz = lfTx[(txRow - 1) * lfCols + txCol];
                    int filterSize = Math.Min(_maxFilter, Math.Min(Av1Constants.TxHeight[prevTxSz], txH));

                    int lvl = Level(adjIdx, 1);
                    if (lvl == 0)
                        lvl = Level(adjIdx - (_miCols << SubY), 1);
                    if (lvl == 0)
                        continue;

                    int lim = _levels.Limits[lvl];
                    FilterEdge(_buf, _stride, _bitDepth, _plane, col * 4 >> SubX, yP, lim & 0xFF, (lim >> 8) & 0xFF, lim >> 16, 0, 1, filterSize);
                }
            }
        }
    }

    /// <summary>
    /// Filters the four samples of one edge segment: for a vertical edge (dx = 1) rows y .. y + 3 at column x, for a
    /// horizontal edge (dy = 1) columns x .. x + 3 at row y.
    /// </summary>
    internal static void FilterEdge<T>(
        T[] buf, int stride, int bitDepth, int plane,
        int x, int y, int limit, int blimit, int thresh, int dx, int dy, int filterSize)
        where T : unmanaged
    {
        if (Vector128.IsHardwareAccelerated)
        {
            FilterEdgeVector(buf, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);
            return;
        }
        FilterEdgeScalar(buf, stride, bitDepth, plane, x, y, limit, blimit, thresh, dx, dy, filterSize);
    }

    internal static void FilterEdgeScalar<T>(
        T[] buf, int stride, int bitDepth, int plane,
        int x, int y, int limit, int blimit, int thresh, int dx, int dy, int filterSize)
        where T : unmanaged
    {
        for (int i = 0; i < 4; i++)
            FilterSample(buf, stride, bitDepth, plane, x + i * dy, y + i * dx, limit, blimit, thresh, dx, dy, filterSize);
    }

    private static int GetFilterLevel(Av1FrameHeader fh, Av1FrameState st, int row, int col, int plane, int pass)
    {
        int idx = row * st.MiCols + col;
        int lfIdx = plane == 0 ? pass : plane + 1;
        int deltaLf = fh.DeltaLfPresent
            ? st.DeltaLfs[idx * 4 + (fh.DeltaLfMulti ? lfIdx : 0)]
            : 0;
        int refFrame = st.RefFrames[idx * 2];
        int mode = st.YModes[idx];
        int modeType = (mode >= Av1Constants.NearestMv && mode != Av1Constants.GlobalMv && mode != Av1Constants.GlobalGlobalMv) ? 1 : 0;
        return Level(fh, lfIdx, st.SegmentIds[idx], deltaLf, refFrame, modeType);
    }

    /// <summary>§7.14.4's filter level of a block from its segment, delta LF, reference frame and mode type.</summary>
    private static int Level(Av1FrameHeader fh, int lfIdx, int segment, int deltaLf, int refFrame, int modeType)
    {
        int lvl = Av1Constants.Clip3(0, 63, deltaLf + fh.LoopFilterLevel[lfIdx]);
        int segFeature = Av1Constants.SegLvlAltLfYV + lfIdx;
        if (fh.SegmentationEnabled && fh.FeatureEnabled[segment, segFeature])
            lvl = Av1Constants.Clip3(0, 63, lvl + fh.FeatureData[segment, segFeature]);

        if (fh.LoopFilterDeltaEnabled)
        {
            int nShift = lvl >> 5;
            if (refFrame <= Av1Constants.IntraFrame)
                lvl = Av1Constants.Clip3(0, 63, lvl + (fh.LoopFilterRefDeltas[Av1Constants.IntraFrame] << nShift));
            else
                lvl = Av1Constants.Clip3(0, 63, lvl + (fh.LoopFilterRefDeltas[refFrame] << nShift) + (fh.LoopFilterModeDeltas[modeType] << nShift));
        }
        return lvl;
    }

    private static void FilterSample<T>(
        T[] buf, int stride, int bitDepth, int plane,
        int x, int y, int limit, int blimit, int thresh, int dx, int dy, int filterSize)
        where T : unmanaged
    {
        int step = dy * stride + dx;
        int pos = y * stride + x;

        int q0 = Px.Get(buf[pos]);
        int q1 = Px.Get(buf[pos + step]);
        int p0 = Px.Get(buf[pos - step]);
        int p1 = Px.Get(buf[pos - step * 2]);

        int bdShift = bitDepth - 8;
        int limitBd = limit << bdShift;
        int blimitBd = blimit << bdShift;

        if (Math.Abs(p1 - p0) > limitBd ||
            Math.Abs(q1 - q0) > limitBd ||
            Math.Abs(p0 - q0) * 2 + (Math.Abs(p1 - q1) >> 1) > blimitBd)
        {
            return;
        }

        int filterLen = filterSize == 4 ? 4
            : plane != 0 ? 6
            : filterSize == 8 ? 8
            : 16;

        int p2 = 0, q2 = 0, p3 = 0, q3 = 0;
        if (filterLen >= 6)
        {
            p2 = Px.Get(buf[pos - step * 3]);
            q2 = Px.Get(buf[pos + step * 2]);
            if (Math.Abs(p2 - p1) > limitBd || Math.Abs(q2 - q1) > limitBd)
                return;
        }
        if (filterLen >= 8)
        {
            p3 = Px.Get(buf[pos - step * 4]);
            q3 = Px.Get(buf[pos + step * 3]);
            if (Math.Abs(p3 - p2) > limitBd || Math.Abs(q3 - q2) > limitBd)
                return;
        }

        int threshBd = thresh << bdShift;
        bool hev = Math.Abs(p1 - p0) > threshBd || Math.Abs(q1 - q0) > threshBd;

        bool flat = false;
        int flatThresh = 1 << bdShift;
        if (filterSize >= 8)
        {
            flat = Math.Abs(p1 - p0) <= flatThresh &&
                   Math.Abs(q1 - q0) <= flatThresh &&
                   Math.Abs(p2 - p0) <= flatThresh &&
                   Math.Abs(q2 - q0) <= flatThresh;
            if (flat && filterLen >= 8)
            {
                flat = Math.Abs(p3 - p0) <= flatThresh &&
                       Math.Abs(q3 - q0) <= flatThresh;
            }
        }

        if (filterSize == 4 || !flat)
        {
            NarrowFilter(buf, pos, step, bitDepth, hev, p1, p0, q0, q1);
            return;
        }

        bool flat2 = false;
        if (filterSize >= 16)
        {
            int p4 = Px.Get(buf[pos - step * 5]);
            int p5 = Px.Get(buf[pos - step * 6]);
            int p6 = Px.Get(buf[pos - step * 7]);
            int q4 = Px.Get(buf[pos + step * 4]);
            int q5 = Px.Get(buf[pos + step * 5]);
            int q6 = Px.Get(buf[pos + step * 6]);
            flat2 = Math.Abs(p4 - p0) <= flatThresh &&
                    Math.Abs(q4 - q0) <= flatThresh &&
                    Math.Abs(p5 - p0) <= flatThresh &&
                    Math.Abs(q5 - q0) <= flatThresh &&
                    Math.Abs(p6 - p0) <= flatThresh &&
                    Math.Abs(q6 - q0) <= flatThresh;
        }

        int log2Size = (filterSize == 8 || !flat2) ? 3 : 4;
        WideFilter(buf, pos, step, plane, log2Size);
    }

    private static void NarrowFilter<T>(T[] buf, int pos, int step, int bitDepth, bool hev, int p1, int p0, int q0, int q1)
        where T : unmanaged
    {
        int half = 1 << (bitDepth - 1);
        int min = -half;
        int max = half - 1;

        int ps1 = p1 - half;
        int ps0 = p0 - half;
        int qs0 = q0 - half;
        int qs1 = q1 - half;

        int filter = hev ? Av1Constants.Clip3(min, max, ps1 - qs1) : 0;
        filter = Av1Constants.Clip3(min, max, filter + 3 * (qs0 - ps0));
        int filter1 = Av1Constants.Clip3(min, max, filter + 4) >> 3;
        int filter2 = Av1Constants.Clip3(min, max, filter + 3) >> 3;

        buf[pos] = Px.Make<T>(Av1Constants.Clip3(min, max, qs0 - filter1) + half);
        buf[pos - step] = Px.Make<T>(Av1Constants.Clip3(min, max, ps0 + filter2) + half);

        if (!hev)
        {
            int f = Av1Constants.Round2(filter1, 1);
            buf[pos + step] = Px.Make<T>(Av1Constants.Clip3(min, max, qs1 - f) + half);
            buf[pos - step * 2] = Px.Make<T>(Av1Constants.Clip3(min, max, ps1 + f) + half);
        }
    }

    private static void WideFilter<T>(T[] buf, int pos, int step, int plane, int log2Size)
        where T : unmanaged
    {
        int n = log2Size == 4 ? 6 : plane == 0 ? 3 : 2;
        int n2 = (log2Size == 3 && plane == 0) ? 0 : 1;

        // Output i is Round2(sum over j in [-n, n] of tap(j) * s[Clip3(-(n + 1), n, i + j)], log2Size), with tap 2 for
        // |j| <= n2 and 1 otherwise. With e[m] = s[Clip3(-(n + 1), n, m)] for m in [-2n, 2n), that sum is the window
        // e[i - n .. i + n] plus e[i - n2 .. i + n2] once more; the window slides by one sample per output. The same
        // integers are added, so the outputs are exactly the per-tap sums. e[k] is held at index k + 2n.
        int o = 2 * n;
        Span<int> e = stackalloc int[24];
        for (int m = -o; m < o; m++)
            e[m + o] = Px.Get(buf[pos + Av1Constants.Clip3(-(n + 1), n, m) * step]);
        int window = 0;
        for (int m = -o; m <= 0; m++)
            window += e[m + o];
        Span<int> f = stackalloc int[12];
        for (int i = -n; i < n; i++)
        {
            int t = window + e[i + o] + (n2 == 1 ? e[i - 1 + o] + e[i + 1 + o] : 0);
            f[i + n] = Av1Constants.Round2(t, log2Size);
            if (i + 1 < n)
                window += e[i + n + 1 + o] - e[i - n + o];
        }
        for (int i = -n; i < n; i++)
            buf[pos + i * step] = Px.Make<T>(f[i + n]);
    }
}
