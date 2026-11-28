namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// Per-frame block metadata produced during tile decoding and consumed by deblocking, CDEF, and loop restoration.
/// </summary>
internal sealed class Av1FrameState
{
    internal readonly int MiRows;

    /// <summary>
    /// Set when the frame's tiles are parsed ahead of their reconstruction: one record set per tile (null for a tile
    /// not decoded yet), reconstructed by <c>Av1FrameDecoder.ReconstructDeferred</c> before the post-filters.
    /// </summary>
    internal Av1TileRecords?[]? DeferredTiles;
    internal readonly int MiCols;
    internal readonly int NumPlanes;
    internal readonly int SubX;
    internal readonly int SubY;

    internal readonly byte[] MiSizes;
    internal readonly byte[] YModes;
    internal readonly byte[] UvModes;
    internal readonly byte[] Skips;
    internal readonly byte[] SkipModes;
    internal readonly byte[] CompGroupIdxs;
    internal readonly byte[] CompoundIdxs;
    internal readonly byte[] InterpFilters; // 2 per MI cell: [vert, horiz]
    internal readonly byte[] SegmentIds;
    internal readonly byte[] InterTxSizes;
    internal readonly byte[] IsInters;
    internal readonly sbyte[] RefFrames; // 2 per MI cell (-1 = NONE, 0 = INTRA_FRAME)
    internal readonly short[] Mvs; // 4 per MI cell: [ref0_y, ref0_x, ref1_y, ref1_x]
    internal readonly sbyte[] DeltaLfs; // 4 per MI cell (when DeltaLfPresent)
    internal readonly byte[] TxTypes; // MiRows * MiCols (disjoint per tile)
    internal readonly byte[]? PaletteSizesY;
    internal readonly byte[]? PaletteSizesUv;
    internal readonly ushort[]? PaletteColorsY;
    internal readonly ushort[]? PaletteColorsUv;

    // LoopfilterTxSizes[plane][planeRow * planeMiCols + planeCol]
    internal readonly byte[][] LoopfilterTxSizes;
    internal readonly int[] LfTxCols;

    // CDEF: one entry per 64x64 block (16x16 MI cells)
    internal readonly int CdefCols;
    internal readonly int CdefRows;
    internal readonly sbyte[] CdefIdx;

    // Loop Restoration unit grids per plane
    internal readonly int[] LrUnitRows = new int[3];
    internal readonly int[] LrUnitCols = new int[3];
    internal readonly byte[][] LrType = new byte[3][];
    internal readonly sbyte[][] LrWiener = new sbyte[3][]; // 6 per unit (2 passes * 3 taps)
    internal readonly byte[][] LrSgrSet = new byte[3][];
    internal readonly sbyte[][] LrSgrXqd = new sbyte[3][]; // 2 per unit

    /// <summary>The session pool the arrays came from (null for a one-shot still): <see cref="Recycle"/> returns them.</summary>
    private readonly Av1PlanePool? _pool;

    private T[] New<T>(int length) where T : unmanaged => _pool is null ? new T[length] : _pool.Rent<T>(length, clear: true);

    /// <summary>Hands the per-MI arrays back to the session pool once the frame is finished and saved.</summary>
    internal void Recycle()
    {
        if (_pool is null)
            return;
        foreach (Array? a in (Array?[])[MiSizes, YModes, UvModes, Skips, SkipModes, CompGroupIdxs, CompoundIdxs, InterpFilters,
                     SegmentIds, InterTxSizes, IsInters, RefFrames, Mvs, DeltaLfs, TxTypes, PaletteSizesY, PaletteSizesUv,
                     PaletteColorsY, PaletteColorsUv, CdefIdx])
            _pool.Return(a);
        foreach (var a in LoopfilterTxSizes)
            _pool.Return(a);
    }

    internal Av1FrameState(Av1SequenceHeader seq, Av1FrameHeader fh, Av1PlanePool? pool = null)
    {
        _pool = pool;
        MiRows = fh.MiRows;
        MiCols = fh.MiCols;
        NumPlanes = seq.NumPlanes;
        SubX = seq.SubsamplingX;
        SubY = seq.SubsamplingY;

        int miCount = MiRows * MiCols;
        MiSizes = New<byte>(miCount);
        YModes = New<byte>(miCount);
        UvModes = New<byte>(miCount);
        Skips = New<byte>(miCount);
        SkipModes = New<byte>(miCount);
        CompGroupIdxs = New<byte>(miCount);
        CompoundIdxs = New<byte>(miCount);
        InterpFilters = New<byte>(miCount * 2);
        SegmentIds = New<byte>(miCount);
        InterTxSizes = New<byte>(miCount);
        IsInters = New<byte>(miCount);
        RefFrames = New<sbyte>(miCount * 2);
        Array.Fill(RefFrames, (sbyte)Av1Constants.NoneFrame);
        Mvs = New<short>(miCount * 4);
        DeltaLfs = fh.DeltaLfPresent ? New<sbyte>(miCount * 4) : [];
        TxTypes = New<byte>(miCount);
        if (fh.AllowScreenContentTools)
        {
            PaletteSizesY = New<byte>(miCount);
            PaletteSizesUv = New<byte>(miCount);
            PaletteColorsY = New<ushort>(miCount * 8);
            PaletteColorsUv = New<ushort>(miCount * 8);
        }

        LoopfilterTxSizes = new byte[NumPlanes][];
        LfTxCols = new int[NumPlanes];
        for (int p = 0; p < NumPlanes; p++)
        {
            int sx = p == 0 ? 0 : SubX;
            int sy = p == 0 ? 0 : SubY;
            int cols = (MiCols + sx) >> sx;
            int rows = (MiRows + sy) >> sy;
            LfTxCols[p] = cols;
            LoopfilterTxSizes[p] = New<byte>(rows * cols);
        }

        CdefCols = (MiCols + 15) >> 4;
        CdefRows = (MiRows + 15) >> 4;
        CdefIdx = New<sbyte>(CdefRows * CdefCols);
        Array.Fill(CdefIdx, (sbyte)-1);

        if (fh.UsesLr)
        {
            for (int p = 0; p < NumPlanes; p++)
            {
                if (fh.FrameRestorationType[p] == Av1Constants.RestoreNone) continue;
                int sx = p == 0 ? 0 : SubX;
                int sy = p == 0 ? 0 : SubY;
                int unitSize = fh.LoopRestorationSize[p];
                int planeH = Av1Constants.Round2(fh.FrameHeight, sy);
                int planeW = Av1Constants.Round2(fh.UpscaledWidth, sx);
                int uRows = Math.Max((planeH + (unitSize >> 1)) / unitSize, 1);
                int uCols = Math.Max((planeW + (unitSize >> 1)) / unitSize, 1);
                LrUnitRows[p] = uRows;
                LrUnitCols[p] = uCols;
                int uCount = uRows * uCols;
                LrType[p] = new byte[uCount];
                LrWiener[p] = new sbyte[uCount * 6];
                LrSgrSet[p] = new byte[uCount];
                LrSgrXqd[p] = new sbyte[uCount * 2];
            }
        }
    }
}
