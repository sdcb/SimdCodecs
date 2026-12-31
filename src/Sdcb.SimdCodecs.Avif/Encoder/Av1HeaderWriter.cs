namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>What a coded sequence (a still picture, or an image sequence's track) fixes for all its frames.</summary>
internal sealed record Av1SequenceConfig
{
    internal required int Width { get; init; }
    internal required int Height { get; init; }
    internal required int BitDepth { get; init; }
    internal bool Monochrome { get; init; }
    internal int SubX { get; init; } = 1;
    internal int SubY { get; init; } = 1;
    /// <summary>A single key frame with the reduced header; otherwise a sequence that may hold inter frames.</summary>
    internal bool Still { get; init; } = true;
    internal int ColorPrimaries { get; init; } = 2;
    internal int TransferCharacteristics { get; init; } = 2;
    internal int MatrixCoefficients { get; init; } = 2;
    internal bool FullRange { get; init; } = true;

    internal int Profile => BitDepth == 12 || (!Monochrome && SubX == 1 && SubY == 0) ? 2 : !Monochrome && SubX == 0 ? 1 : 0;

    /// <summary>
    /// seq_level_idx (Annex A.3): the lowest level whose picture size and dimensions hold the frame, or 31 (maximum
    /// parameters) when none does.
    /// </summary>
    internal int Level
    {
        get
        {
            long area = (long)Width * Height;
            ReadOnlySpan<int> level = [0, 1, 4, 5, 8, 12, 16];
            ReadOnlySpan<int> size = [147456, 278784, 665856, 1065024, 2359296, 8912896, 35651584];
            ReadOnlySpan<int> maxW = [2048, 2816, 4352, 5504, 6144, 8192, 16384];
            ReadOnlySpan<int> maxH = [1152, 1584, 2448, 3096, 3456, 4352, 8704];
            for (int i = 0; i < level.Length; i++)
            {
                if (area <= size[i] && Width <= maxW[i] && Height <= maxH[i])
                    return level[i];
            }
            return 31;
        }
    }
}

/// <summary>What one frame's header says; everything not here has one fixed value (see <see cref="Av1HeaderWriter"/>).</summary>
internal sealed record Av1FrameConfig
{
    internal bool Key { get; init; } = true;
    internal int BaseQIdx { get; init; }
    internal int DeltaQChromaDc { get; init; }
    internal int DeltaQChromaAc { get; init; }
    internal bool ScreenContent { get; init; }
    internal int[] LoopFilter { get; init; } = [0, 0, 0, 0];
    internal int CdefDamping { get; init; } = 3;
    internal int CdefBits { get; init; }
    /// <summary>primary &lt;&lt; 2 | secondary code, per strength index.</summary>
    internal int[] CdefY { get; init; } = [0];
    internal int[] CdefUv { get; init; } = [0];
    internal bool ReducedTxSet { get; init; }
    /// <summary>Tile columns and rows beyond what the frame's size requires, as log2.</summary>
    internal int ExtraTileColsLog2 { get; init; }
    internal int ExtraTileRowsLog2 { get; init; }
    internal bool Lossless => BaseQIdx == 0 && DeltaQChromaAc == 0 && DeltaQChromaDc == 0;
}

/// <summary>
/// Writes sequence and frame headers (§5.5, §5.9). The encoder reads each header back with the decoder's own parser and
/// works from that, so the header it codes with and the one in the file cannot disagree.
/// </summary>
internal static class Av1HeaderWriter
{
    /// <summary>Bytes of each tile's size field.</summary>
    internal const int TileSizeBytes = 4;

    internal static byte[] Sequence(Av1SequenceConfig c)
    {
        var w = new Av1BitWriter();
        w.Bits(c.Profile, 3);
        w.Flag(c.Still);
        w.Flag(c.Still); // reduced_still_picture_header
        if (c.Still)
        {
            w.Bits(c.Level, 5);
        }
        else
        {
            w.Flag(false); // timing_info_present_flag
            w.Flag(false); // initial_display_delay_present_flag
            w.Bits(0, 5);  // operating_points_cnt_minus_1
            w.Bits(0, 12); // operating_point_idc
            w.Bits(c.Level, 5);
            if (c.Level > 7)
                w.Flag(false); // seq_tier
        }
        int wBits = Av1Constants.FloorLog2(Math.Max(1, c.Width - 1)) + 1;
        int hBits = Av1Constants.FloorLog2(Math.Max(1, c.Height - 1)) + 1;
        w.Bits(wBits - 1, 4);
        w.Bits(hBits - 1, 4);
        w.Bits(c.Width - 1, wBits);
        w.Bits(c.Height - 1, hBits);
        if (!c.Still)
            w.Flag(false); // frame_id_numbers_present_flag
        w.Flag(false); // use_128x128_superblock
        w.Flag(true);  // enable_filter_intra
        w.Flag(true);  // enable_intra_edge_filter
        if (!c.Still)
        {
            w.Flag(false); // enable_interintra_compound
            w.Flag(false); // enable_masked_compound
            w.Flag(false); // enable_warped_motion
            w.Flag(false); // enable_dual_filter
            w.Flag(false); // enable_order_hint
            w.Flag(true);  // seq_choose_screen_content_tools
            w.Flag(true);  // seq_choose_integer_mv
        }
        w.Flag(false); // enable_superres
        w.Flag(true);  // enable_cdef
        w.Flag(false); // enable_restoration

        // color_config()
        w.Flag(c.BitDepth > 8);
        if (c.Profile == 2 && c.BitDepth > 8)
            w.Flag(c.BitDepth == 12);
        if (c.Profile != 1)
            w.Flag(c.Monochrome);
        bool described = c.ColorPrimaries != 2 || c.TransferCharacteristics != 2 || c.MatrixCoefficients != 2;
        w.Flag(described);
        if (described)
        {
            w.Bits(c.ColorPrimaries, 8);
            w.Bits(c.TransferCharacteristics, 8);
            w.Bits(c.MatrixCoefficients, 8);
        }
        if (c.Monochrome)
        {
            w.Flag(c.FullRange);
        }
        else
        {
            if (!(c.ColorPrimaries == 1 && c.TransferCharacteristics == 13 && c.MatrixCoefficients == 0))
            {
                w.Flag(c.FullRange);
                if (c.Profile == 2 && c.BitDepth == 12)
                {
                    w.Bits(c.SubX, 1);
                    if (c.SubX != 0)
                        w.Bits(c.SubY, 1);
                }
                if (c.SubX != 0 && c.SubY != 0)
                    w.Bits(0, 2); // chroma_sample_position: unknown (taken as centred)
            }
            w.Flag(false); // separate_uv_delta_q
        }
        w.Flag(false); // film_grain_params_present
        w.TrailingBits();
        return w.Bytes.ToArray();
    }

    /// <summary>
    /// uncompressed_header(), byte aligned. An inter frame predicts from slot 0 alone (all seven references name it) and
    /// starts from that frame's CDFs; every frame replaces slot 0.
    /// </summary>
    internal static byte[] Frame(Av1SequenceConfig s, Av1FrameConfig f)
    {
        var w = new Av1BitWriter();
        if (!s.Still)
        {
            w.Flag(false); // show_existing_frame
            w.Bits(f.Key ? Av1Constants.KeyFrame : Av1Constants.InterFrame, 2);
            w.Flag(true);  // show_frame
            if (!f.Key)
                w.Flag(false); // error_resilient_mode
        }
        w.Flag(false); // disable_cdf_update
        w.Flag(f.ScreenContent);
        if (f.ScreenContent)
            w.Flag(false); // force_integer_mv (ignored on an intra frame)
        if (!s.Still)
        {
            w.Flag(false); // frame_size_override_flag
            if (!f.Key)
            {
                w.Bits(0, 3); // primary_ref_frame: LAST_FRAME
                w.Bits(1, 8); // refresh_frame_flags
                for (int i = 0; i < Av1Constants.RefsPerFrame; i++)
                    w.Bits(0, 3); // ref_frame_idx
            }
        }
        w.Flag(false); // render_and_frame_size_different
        if (f.Key)
        {
            if (f.ScreenContent)
                w.Flag(false); // allow_intrabc
        }
        else
        {
            w.Flag(false); // allow_high_precision_mv
            w.Flag(true);  // is_filter_switchable
            w.Flag(false); // is_motion_mode_switchable
        }
        if (!s.Still)
            w.Flag(false); // disable_frame_end_update_cdf

        TileInfo(w, s, f);

        w.Bits(f.BaseQIdx, 8);
        w.Flag(false); // DeltaQYDc
        if (!s.Monochrome)
        {
            DeltaQ(w, f.DeltaQChromaDc);
            DeltaQ(w, f.DeltaQChromaAc);
        }
        w.Flag(false); // using_qmatrix
        w.Flag(false); // segmentation_enabled
        if (f.BaseQIdx > 0)
            w.Flag(false); // delta_q_present
        if (!f.Lossless)
        {
            w.Bits(f.LoopFilter[0], 6);
            w.Bits(f.LoopFilter[1], 6);
            if (!s.Monochrome && (f.LoopFilter[0] | f.LoopFilter[1]) != 0)
            {
                w.Bits(f.LoopFilter[2], 6);
                w.Bits(f.LoopFilter[3], 6);
            }
            w.Bits(0, 3);  // loop_filter_sharpness
            w.Flag(false); // loop_filter_delta_enabled

            w.Bits(f.CdefDamping - 3, 2);
            w.Bits(f.CdefBits, 2);
            for (int i = 0; i < 1 << f.CdefBits; i++)
            {
                w.Bits(f.CdefY[i], 6);
                if (!s.Monochrome)
                    w.Bits(f.CdefUv[i], 6);
            }
            w.Flag(true); // tx_mode_select
        }
        if (!f.Key)
            w.Flag(false); // reference_select
        w.Flag(f.ReducedTxSet);
        if (!f.Key)
            w.Bits(0, 7); // is_global for each reference
        return w.Bytes.ToArray();
    }

    private static void DeltaQ(Av1BitWriter w, int delta)
    {
        w.Flag(delta != 0);
        if (delta != 0)
            w.Su(delta, 7);
    }

    private static int TileLog2(int blkSize, int target)
    {
        int k = 0;
        while ((blkSize << k) < target) k++;
        return k;
    }

    /// <summary>tile_info(): uniform spacing with the fewest tiles the size allows plus the configured extra splits.</summary>
    private static void TileInfo(Av1BitWriter w, Av1SequenceConfig s, Av1FrameConfig f)
    {
        int sbCols = (s.Width + 63) >> 6;
        int sbRows = (s.Height + 63) >> 6;
        int minCols = TileLog2(Av1Constants.MaxTileWidth >> 6, sbCols);
        int maxCols = TileLog2(1, Math.Min(sbCols, Av1Constants.MaxTileCols));
        int maxRows = TileLog2(1, Math.Min(sbRows, Av1Constants.MaxTileRows));
        int minTiles = Math.Max(minCols, TileLog2(Av1Constants.MaxTileArea >> 12, sbRows * sbCols));
        w.Flag(true); // uniform_tile_spacing_flag
        int cols = Increment(w, minCols, maxCols, f.ExtraTileColsLog2);
        int rows = Increment(w, Math.Max(minTiles - cols, 0), maxRows, f.ExtraTileRowsLog2);
        if (cols + rows > 0)
        {
            w.Bits(0, cols + rows); // context_update_tile_id
            w.Bits(TileSizeBytes - 1, 2);
        }
    }

    private static int Increment(Av1BitWriter w, int log2, int max, int extra)
    {
        while (log2 < max)
        {
            bool more = extra-- > 0;
            w.Flag(more);
            if (!more) break;
            log2++;
        }
        return log2;
    }
}
