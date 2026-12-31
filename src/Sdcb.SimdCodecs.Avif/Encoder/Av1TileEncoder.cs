using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>How hard the encoder looks for a block's coding, by effort (0 fastest, 9 slowest).</summary>
internal sealed record Av1Search
{
    /// <summary>Intra modes that survive the Hadamard screening into full rate-distortion coding.</summary>
    internal int LumaModes { get; init; } = 3;
    internal int ChromaModes { get; init; } = 2;
    /// <summary>Whether directional modes try the six angle offsets around each shortlisted angle.</summary>
    internal bool AngleDeltas { get; init; } = true;
    /// <summary>0: the mode's own transform type and DCT; 1: every type of the block's set for the chosen mode; 2: for every candidate.</summary>
    internal int TxTypes { get; init; } = 1;
    /// <summary>How many of the transform types, the most compact by their coefficients' sum, are quantized and priced.</summary>
    internal int TxTypesPriced { get; init; } = 2;
    /// <summary>Screens the eight directions and their angle offsets coarse to fine instead of all of them.</summary>
    internal bool FastAngles { get; init; } = true;
    /// <summary>
    /// The source variance, in squared quantizer steps, below which a block is not split and above which a 32x32 or 64x64
    /// block is not tried whole.
    /// </summary>
    internal double KeepBelow { get; init; }
    internal double SplitAbove { get; init; } = double.PositiveInfinity;
    /// <summary>Transform splits tried below the largest size.</summary>
    internal int TxDepth { get; init; } = 1;
    /// <summary>0: square blocks; 1: halves; 2: also the T-shaped and four-way partitions.</summary>
    internal int Partitions { get; init; } = 1;
    /// <summary>Rate-distortion optimised quantization.</summary>
    internal bool Rdoq { get; init; } = true;
    internal bool FilterIntra { get; init; } = true;
    internal bool Cfl { get; init; } = true;
    internal bool Palette { get; init; } = true;
    /// <summary>The smallest square block split into (4: down to 4x4).</summary>
    internal int MinBlock { get; init; } = 4;
    /// <summary>Motion search range in whole pixels, and how many candidates get full coding.</summary>
    internal int MotionRange { get; init; } = 32;
    internal int InterModes { get; init; } = 2;

    // Tuned with the benchmark's encode command (BD-rate against CPU time); each step roughly buys 1-4% for 1.3-1.8 times the time.
    internal static Av1Search ForEffort(int effort) => effort switch
    {
        0 => new() { LumaModes = 1, ChromaModes = 1, AngleDeltas = false, TxTypes = 0, TxDepth = 0, Partitions = 0, FilterIntra = false, Cfl = false, Rdoq = false, MinBlock = 8, KeepBelow = 2, SplitAbove = 1, MotionRange = 16, InterModes = 1 },
        1 => new() { LumaModes = 1, ChromaModes = 1, AngleDeltas = false, TxTypes = 0, TxDepth = 0, Partitions = 0, FilterIntra = false, MinBlock = 8, KeepBelow = 1, SplitAbove = 1, MotionRange = 16, InterModes = 1 },
        2 => new() { LumaModes = 1, ChromaModes = 1, AngleDeltas = false, TxTypes = 0, TxDepth = 0, Partitions = 0, FilterIntra = false, MinBlock = 8, KeepBelow = 0.3, SplitAbove = 1, InterModes = 1 },
        3 => new() { LumaModes = 1, ChromaModes = 1, TxTypes = 1, TxDepth = 0, Partitions = 0, FilterIntra = false, MinBlock = 8, KeepBelow = 0.2, SplitAbove = 2, InterModes = 1 },
        4 => new() { LumaModes = 1, ChromaModes = 1, TxTypes = 1, TxDepth = 0, Partitions = 0, KeepBelow = 0.1, SplitAbove = 2 },
        5 => new() { LumaModes = 2, ChromaModes = 1, TxTypes = 1, TxDepth = 1, Partitions = 0, SplitAbove = 3 },
        6 => new() { LumaModes = 2, ChromaModes = 2, TxTypes = 1, TxDepth = 1, Partitions = 1, SplitAbove = 3, MotionRange = 64 },
        7 => new() { LumaModes = 3, ChromaModes = 2, TxTypes = 1, TxDepth = 2, TxTypesPriced = 3, Partitions = 1, SplitAbove = 10, MotionRange = 64, InterModes = 3 },
        8 => new() { LumaModes = 3, ChromaModes = 3, TxTypes = 2, TxDepth = 2, TxTypesPriced = 3, FastAngles = false, Partitions = 2, MotionRange = 64, InterModes = 3 },
        _ => new() { LumaModes = 6, ChromaModes = 5, TxTypes = 2, TxDepth = 2, TxTypesPriced = 7, FastAngles = false, Partitions = 2, MotionRange = 128, InterModes = 4 },
    };
}

/// <summary>How one block is coded: what the search decides and the final pass writes.</summary>
internal sealed class Av1BlockChoice
{
    internal int Row, Col, Size;
    internal bool Skip, IsInter;
    internal int YMode, AngleY, UvMode, AngleUv, CflU, CflV;
    internal bool FilterIntra;
    internal int FilterIntraMode;
    internal int TxSize;
    /// <summary>The luma transform type of each transform block in coding order (an all-zero one has none).</summary>
    internal readonly byte[] TxTypes = new byte[16];
    internal int[] PaletteY = [], PaletteU = [], PaletteV = [];
    internal byte[]? MapY, MapUv;
    internal int MvY, MvX, RefMvIdx, Filter;
}

/// <summary>A node of a superblock's partition tree: blocks, or four children of a split (null outside the frame).</summary>
internal sealed class Av1PartitionNode
{
    internal int Partition;
    internal readonly List<Av1BlockChoice> Blocks = [];
    internal Av1PartitionNode?[]? Children;
}

internal sealed partial class Av1TileDecoder
{
    /// <summary>
    /// The encoder of one tile. It is nested in the tile decoder and drives an instance of it: block geometry, contexts,
    /// CDFs, prediction and reconstruction are the decoder's own code and state, so the two cannot drift apart; what is
    /// written here is the search and the mirror image of the syntax.
    /// <para>
    /// Each superblock is searched with symbol costs taken from the CDFs at its start, then coded for good: the final
    /// pass repeats the chosen blocks' prediction and transforms in bitstream order while it writes them.
    /// </para>
    /// </summary>
    internal sealed partial class Encoder
    {
        private readonly Av1TileDecoder _d;
        private readonly Av1EncoderPixels _pixels;
        private readonly Av1Search _search;
        private readonly Av1SymbolEncoder _sym;
        private readonly bool _lossless;
        private readonly int _planes;

        /// <summary>Squared error worth one bit, and one 1/512 bit.</summary>
        private readonly double _lambda, _lambdaUnit;

        /// <summary>For the tests: picks blocks' codings at random instead of by cost, to reach syntax the search seldom chooses.</summary>
        private readonly Random? _random;

        private readonly float[] _residual = new float[64 * 64];
        private float[] _coef = new float[64 * 64];
        private int[] _level = new int[1024];
        private int[] _bestLevel = new int[1024];
        private readonly byte[] _lv = new byte[36 * 36];

        /// <summary>Where each 64x64 block's cdef_idx literal sits among the tile's symbols (3 bits reserved).</summary>
        internal List<(int Row, int Col, int At)> CdefLiterals { get; } = [];

        internal Encoder(Av1TileDecoder decoder, Av1EncoderPixels pixels, Av1Search search, double lambda, Random? random = null)
        {
            _d = decoder;
            _pixels = pixels;
            _search = search;
            _random = random;
            _sym = new Av1SymbolEncoder(decoder._fh.DisableCdfUpdate);
            _lossless = decoder._fh.CodedLossless;
            _planes = decoder._seq.NumPlanes;
            _lambda = _lossless ? 1 : lambda;
            _lambdaUnit = _lambda / 512;
            for (int i = 0; i < _saves.Length; i++)
                _saves[i] = new RegionSave();
        }

        /// <summary>
        /// For the tests: throws when a superblock's final reconstruction is not the one the search made. A lossless encode
        /// relies on their being equal: a block found to need no residual is coded without one.
        /// </summary>
        internal bool VerifySearch { get; init; }

        private void CheckSearch(int r, int c)
        {
            var searched = (ushort[])_saves[0].Pixels.Clone();
            MovePixels(_saves[0].Pixels, r, c, Av1Constants.Block64x64, 0, _planes, save: true);
            for (int p = 0; p < _planes; p++)
            {
                PlaneRectangle(p, r, c, Av1Constants.Block64x64, out _, out _, out int w, out int h);
                if (!searched.AsSpan(p * 4096, w * h).SequenceEqual(_saves[0].Pixels.AsSpan(p * 4096, w * h)))
                    throw new InvalidOperationException($"The final pass of the superblock at ({r}, {c}) differs from the search in plane {p}.");
            }
        }

        internal Av1CdfState Cdfs => _d._cdf;
        internal Av1SymbolEncoder Symbols => _sym;

        /// <summary>Searches and codes the tile's symbols; <see cref="Av1SymbolEncoder.Finish"/> makes its bytes.</summary>
        internal void EncodeTile(int tileRow, int tileCol, CancellationToken cancellationToken)
        {
            var d = _d;
            d._miRowStart = d._fh.MiRowStarts[tileRow];
            d._miRowEnd = d._fh.MiRowStarts[tileRow + 1];
            d._miColStart = d._fh.MiColStarts[tileCol];
            d._miColEnd = d._fh.MiColStarts[tileCol + 1];
            d._currentQIndex = d._fh.BaseQIdx;
            d._cdf.CopyFrom(d._fh.InitialCdfs, resetCounts: false);
            d.ClearAboveContext();
            for (int r = d._miRowStart; r < d._miRowEnd; r += 16)
            {
                cancellationToken.ThrowIfCancellationRequested();
                d.ClearLeftContext();
                for (int c = d._miColStart; c < d._miColEnd; c += 16)
                {
                    BuildCosts();
                    MeasureSource(r, c);
                    d.ClearCdef(r, c);
                    d.ClearBlockDecodedFlags(r, c, 16);
                    SaveContexts(_superblockContexts, r, c, Av1Constants.Block64x64);
                    SearchPartition(r, c, Av1Constants.Block64x64, 0, double.PositiveInfinity, out var node);

                    if (VerifySearch)
                        MovePixels(_saves[0].Pixels, r, c, Av1Constants.Block64x64, 0, _planes, save: true);

                    RestoreContexts(_superblockContexts, r, c, Av1Constants.Block64x64);
                    d.ClearBlockDecodedFlags(r, c, 16);
                    ForgetReferences(r, c, Av1Constants.Block64x64);
                    CodePartition(node!, r, c, Av1Constants.Block64x64);
                    if (VerifySearch)
                        CheckSearch(r, c);
                }
            }
        }

        // ----- Block geometry -----

        /// <summary>Points the decoder at a block: what DecodeBlock derives from its position and size.</summary>
        private void SetBlock(int r, int c, int size)
        {
            var d = _d;
            d._miRow = r;
            d._miCol = c;
            d._miSize = size;
            int bw4 = Av1Constants.Num4x4BlocksWide[size], bh4 = Av1Constants.Num4x4BlocksHigh[size];
            int subX = d._seq.SubsamplingX, subY = d._seq.SubsamplingY;
            d._hasChroma = _planes > 1
                && !(bh4 == 1 && subY != 0 && (r & 1) == 0)
                && !(bw4 == 1 && subX != 0 && (c & 1) == 0);
            d._availU = d.IsInside(r - 1, c);
            d._availL = d.IsInside(r, c - 1);
            d._availUChroma = d._hasChroma && (subY != 0 && bh4 == 1 ? d.IsInside(r - 2, c) : d._availU);
            d._availLChroma = d._hasChroma && (subX != 0 && bw4 == 1 ? d.IsInside(r, c - 2) : d._availL);
            d._lossless = _lossless;
            d._segmentId = 0;
            d._skipMode = false;
            d._useIntrabc = false;
            d._isInterIntra = false;
            d._motionMode = Av1Constants.MotionSimple;
            d._compoundType = Av1Constants.CompoundAverage;
            d._compGroupIdx = 0;
            d._compoundIdx = 1;
            d._refFrame1 = Av1Constants.NoneFrame;
            d._mv1Y = d._mv1X = 0;
        }

        /// <summary>Loads a block's choice into the decoder's current-block fields.</summary>
        private void Load(Av1BlockChoice b)
        {
            var d = _d;
            d._skip = b.Skip;
            d._isInter = b.IsInter;
            d._yMode = b.YMode;
            d._uvMode = b.UvMode;
            d._angleDeltaY = b.AngleY;
            d._angleDeltaUv = b.AngleUv;
            d._cflAlphaU = b.CflU;
            d._cflAlphaV = b.CflV;
            d._useFilterIntra = b.FilterIntra;
            d._filterIntraMode = b.FilterIntraMode;
            d._txSize = b.TxSize;
            d._paletteSizeY = b.PaletteY.Length;
            d._paletteSizeUv = b.PaletteU.Length;
            b.PaletteY.CopyTo(d._curPalY, 0);
            b.PaletteU.CopyTo(d._curPalU, 0);
            b.PaletteV.CopyTo(d._curPalV, 0);
            b.MapY?.CopyTo(d._colorMapY, 0);
            b.MapUv?.CopyTo(d._colorMapUv, 0);
            d._refFrame0 = b.IsInter ? Av1Constants.LastFrame : Av1Constants.IntraFrame;
            d._mv0Y = b.MvY;
            d._mv0X = b.MvX;
            d._refMvIdx = b.RefMvIdx;
            d._interpFilterV = d._interpFilterH = b.IsInter ? b.Filter : Av1Constants.Bilinear;
        }

        /// <summary>Stores the loaded block's per-4x4 state, as DecodeBlock and ReadBlockTxSize do.</summary>
        private void StoreModeInfo()
        {
            var d = _d;
            var st = d._st;
            int miCols = st.MiCols;
            int rEnd = Math.Min(d._miRow + Av1Constants.Num4x4BlocksHigh[d._miSize], st.MiRows);
            int w = Math.Min(Av1Constants.Num4x4BlocksWide[d._miSize], miCols - d._miCol);
            for (int r = d._miRow; r < rEnd; r++)
            {
                int at = r * miCols + d._miCol;
                st.IsInters.AsSpan(at, w).Fill(d._isInter ? (byte)1 : (byte)0);
                st.SkipModes.AsSpan(at, w).Clear();
                st.Skips.AsSpan(at, w).Fill(d._skip ? (byte)1 : (byte)0);
                st.MiSizes.AsSpan(at, w).Fill((byte)d._miSize);
                st.SegmentIds.AsSpan(at, w).Clear();
                st.YModes.AsSpan(at, w).Fill((byte)d._yMode);
                st.InterTxSizes.AsSpan(at, w).Fill((byte)d._txSize);
                if (d._hasChroma)
                    st.UvModes.AsSpan(at, w).Fill((byte)d._uvMode);
                for (int i = at; i < at + w; i++)
                {
                    st.RefFrames[i * 2] = (sbyte)d._refFrame0;
                    st.RefFrames[i * 2 + 1] = Av1Constants.NoneFrame;
                }
                if (d._isInter)
                {
                    for (int i = at; i < at + w; i++)
                    {
                        st.Mvs[i * 4] = (short)d._mv0Y;
                        st.Mvs[i * 4 + 1] = (short)d._mv0X;
                        st.Mvs[i * 4 + 2] = 0;
                        st.Mvs[i * 4 + 3] = 0;
                        st.InterpFilters[i * 2] = (byte)d._interpFilterV;
                        st.InterpFilters[i * 2 + 1] = (byte)d._interpFilterH;
                        st.CompGroupIdxs[i] = 0;
                        st.CompoundIdxs[i] = 1;
                    }
                }
                if (d._paletteSizesY is not null)
                {
                    for (int i = at; i < at + w; i++)
                    {
                        d._paletteSizesY[i] = (byte)d._paletteSizeY;
                        d._paletteSizesUv![i] = (byte)d._paletteSizeUv;
                        for (int k = 0; k < d._paletteSizeY; k++)
                            d._paletteColorsY![i * 8 + k] = (ushort)d._curPalY[k];
                        for (int k = 0; k < d._paletteSizeUv; k++)
                            d._paletteColorsUv![i * 8 + k] = (ushort)d._curPalU[k];
                    }
                }
            }
        }

        // ----- Final pass: the mirror image of DecodePartition / DecodeBlock -----

        private void CodePartition(Av1PartitionNode node, int r, int c, int size)
        {
            CodePartitionSymbol(r, c, size, node.Partition);
            if (node.Children is { } children)
            {
                int half = Av1Constants.Num4x4BlocksWide[size] >> 1;
                int sub = Av1Constants.PartitionSubsize(Av1Constants.PartitionSplit, size);
                for (int i = 0; i < 4; i++)
                {
                    if (children[i] is { } child)
                        CodePartition(child, r + (i >> 1) * half, c + (i & 1) * half, sub);
                }
                return;
            }
            foreach (var block in node.Blocks)
                CodeBlock(block);
        }

        private void CodePartitionSymbol(int r, int c, int size, int partition)
        {
            if (size < Av1Constants.Block8x8) return;
            int half = Av1Constants.Num4x4BlocksWide[size] >> 1;
            bool hasRows = r + half < _d._fh.MiRows, hasCols = c + half < _d._fh.MiCols;
            var cdf = _d.GetPartitionCdf(r, c, size, _d.IsInside(r - 1, c), _d.IsInside(r, c - 1));
            if (hasRows && hasCols)
                _sym.Symbol(cdf, partition);
            else if (hasRows || hasCols)
                _sym.SymbolNoUpdate([(ushort)(32768 - SplitProbability(cdf, size, hasCols)), 32768, 0], partition == Av1Constants.PartitionSplit ? 1 : 0);
        }

        /// <summary>split_or_horz (at the bottom edge) and split_or_vert (at the right edge): the probability of a split.</summary>
        private static int SplitProbability(ReadOnlySpan<ushort> cdf, int size, bool horz)
        {
            ReadOnlySpan<int> parts = horz
                ? [Av1Constants.PartitionVert, Av1Constants.PartitionSplit, Av1Constants.PartitionHorzA, Av1Constants.PartitionVertA, Av1Constants.PartitionVertB, Av1Constants.PartitionVert4]
                : [Av1Constants.PartitionHorz, Av1Constants.PartitionSplit, Av1Constants.PartitionHorzA, Av1Constants.PartitionHorzB, Av1Constants.PartitionVertA, Av1Constants.PartitionHorz4];
            int sum = 0;
            foreach (int p in parts[..(size == Av1Constants.Block128x128 ? 5 : 6)])
                sum += cdf[p] - cdf[p - 1];
            return sum;
        }

        private void CodeBlock(Av1BlockChoice b)
        {
            var d = _d;
            SetBlock(b.Row, b.Col, b.Size);
            Load(b);
            if (d._fh.FrameIsIntra)
            {
                CodeSkip();
                CodeCdef();
                int above = Av1Constants.IntraModeContext[d._availU ? d._st.YModes[(b.Row - 1) * d._st.MiCols + b.Col] : Av1Constants.DcPred];
                int left = Av1Constants.IntraModeContext[d._availL ? d._st.YModes[b.Row * d._st.MiCols + b.Col - 1] : Av1Constants.DcPred];
                _sym.Symbol(d._cdf.IntraFrameYMode.AsSpan((above * 5 + left) * 14, 14), b.YMode);
                CodeIntraTail(b);
            }
            else
            {
                LoadNeighbourReferences();
                CodeSkip();
                CodeCdef();
                _sym.Symbol(IsInterCdf(), b.IsInter ? 1 : 0);
                if (b.IsInter)
                {
                    CodeInterModeInfo(b);
                }
                else
                {
                    _sym.Symbol(d._cdf.YMode.AsSpan(Av1Constants.SizeGroup[b.Size] * 14, 14), b.YMode);
                    CodeIntraTail(b);
                }
            }
            if (b.PaletteY.Length > 0)
                CodePaletteMap(b.MapY!, b.PaletteY.Length, chroma: false);
            if (b.PaletteU.Length > 0)
                CodePaletteMap(b.MapUv!, b.PaletteU.Length, chroma: true);
            CodeTxSize(b);
            if (b.Skip)
                d.ResetBlockContext(Av1Constants.Num4x4BlocksWide[b.Size], Av1Constants.Num4x4BlocksHigh[b.Size]);
            StoreModeInfo();
            if (b.IsInter)
                d.ComputePrediction();
            CodeResidual(b);
        }

        private Span<ushort> SkipCdf()
        {
            var d = _d;
            int ctx = 0;
            if (d._availU) ctx += d._st.Skips[(d._miRow - 1) * d._st.MiCols + d._miCol];
            if (d._availL) ctx += d._st.Skips[d._miRow * d._st.MiCols + d._miCol - 1];
            return d._cdf.Skip.AsSpan(ctx * 3, 3);
        }

        private void CodeSkip() => _sym.Symbol(SkipCdf(), _d._skip ? 1 : 0);

        /// <summary>cdef_idx: a placeholder for the frame encoder to fill in once the strengths are chosen.</summary>
        private void CodeCdef()
        {
            var d = _d;
            if (d._skip || _lossless) return;
            ref sbyte idx = ref d._st.CdefIdx[(d._miRow >> 4) * d._st.CdefCols + (d._miCol >> 4)];
            if (idx != -1) return;
            idx = 0;
            CdefLiterals.Add((d._miRow >> 4, d._miCol >> 4, _sym.Count));
            _sym.Literal(0, 3);
        }

        private bool CflAllowed()
        {
            var d = _d;
            return _lossless
                ? d.GetPlaneResidualSize(d._miSize, 1) == Av1Constants.Block4x4
                : Math.Max(Av1Constants.BlockWidth[d._miSize], Av1Constants.BlockHeight[d._miSize]) <= 32;
        }

        private bool FilterIntraAllowed(int yMode, bool palette) =>
            yMode == Av1Constants.DcPred && !palette
            && Math.Max(Av1Constants.BlockWidth[_d._miSize], Av1Constants.BlockHeight[_d._miSize]) <= 32;

        private bool PaletteAllowed() =>
            _d._fh.AllowScreenContentTools && _d._miSize >= Av1Constants.Block8x8;

        private Span<ushort> AngleCdf(int mode) => _d._cdf.AngleDelta.AsSpan((mode - Av1Constants.VPred) * 8, 8);

        private Span<ushort> UvModeCdf(int yMode) => CflAllowed()
            ? _d._cdf.UvModeCflAllowed.AsSpan(yMode * 15, 15)
            : _d._cdf.UvModeCflNotAllowed.AsSpan(yMode * 14, 14);

        private void CodeIntraTail(Av1BlockChoice b)
        {
            var d = _d;
            bool angles = b.Size >= Av1Constants.Block8x8;
            if (angles && IsDirectionalMode(b.YMode))
                _sym.Symbol(AngleCdf(b.YMode), b.AngleY + 3);
            if (d._hasChroma)
            {
                _sym.Symbol(UvModeCdf(b.YMode), b.UvMode);
                if (b.UvMode == Av1Constants.UvCflPred)
                {
                    int signU = Math.Sign(b.CflU) switch { 0 => 0, < 0 => 1, _ => 2 };
                    int signV = Math.Sign(b.CflV) switch { 0 => 0, < 0 => 1, _ => 2 };
                    _sym.Symbol(d._cdf.CflSign, signU * 3 + signV - 1);
                    if (signU != 0)
                        _sym.Symbol(d._cdf.CflAlpha.AsSpan(((signU - 1) * 3 + signV) * 17, 17), Math.Abs(b.CflU) - 1);
                    if (signV != 0)
                        _sym.Symbol(d._cdf.CflAlpha.AsSpan(((signV - 1) * 3 + signU) * 17, 17), Math.Abs(b.CflV) - 1);
                }
                if (angles && IsDirectionalMode(b.UvMode))
                    _sym.Symbol(AngleCdf(b.UvMode), b.AngleUv + 3);
            }
            if (PaletteAllowed())
                CodePaletteModeInfo(b);
            if (FilterIntraAllowed(b.YMode, b.PaletteY.Length > 0))
            {
                _sym.Symbol(d._cdf.FilterIntra.AsSpan(b.Size * 3, 3), b.FilterIntra ? 1 : 0);
                if (b.FilterIntra)
                    _sym.Symbol(d._cdf.FilterIntraMode, b.FilterIntraMode);
            }
        }

        private Span<ushort> TxDepthCdf()
        {
            var d = _d;
            int size = d._miSize, miCols = d._st.MiCols;
            int max = Av1Constants.MaxTxSizeRect[size];
            int above = (d._miRow - 1) * miCols + d._miCol, left = d._miRow * miCols + d._miCol - 1;
            int aboveW = !d._availU ? 0 : d._st.IsInters[above] != 0 ? Av1Constants.BlockWidth[d._st.MiSizes[above]] : d.GetAboveTxWidth(d._miRow, d._miCol);
            int leftH = !d._availL ? 0 : d._st.IsInters[left] != 0 ? Av1Constants.BlockHeight[d._st.MiSizes[left]] : d.GetLeftTxHeight(d._miRow, d._miCol);
            int ctx = (aboveW >= Av1Constants.TxWidth[max] ? 1 : 0) + (leftH >= Av1Constants.TxHeight[max] ? 1 : 0);
            return Av1Constants.MaxTxDepth[size] switch
            {
                4 => d._cdf.Tx64x64.AsSpan(ctx * 4, 4),
                3 => d._cdf.Tx32x32.AsSpan(ctx * 4, 4),
                2 => d._cdf.Tx16x16.AsSpan(ctx * 4, 4),
                _ => d._cdf.Tx8x8.AsSpan(ctx * 3, 3),
            };
        }

        /// <summary>How many splits of the block's largest transform give <paramref name="txSize"/>.</summary>
        private static int DepthOf(int size, int txSize)
        {
            int depth = 0;
            for (int t = Av1Constants.MaxTxSizeRect[size]; t != txSize; t = Av1Constants.SplitTxSize[t])
                depth++;
            return depth;
        }

        private void CodeTxSize(Av1BlockChoice b)
        {
            if (_lossless || b.Size == Av1Constants.Block4x4) return;
            if (!b.IsInter)
                _sym.Symbol(TxDepthCdf(), DepthOf(b.Size, b.TxSize));
            else if (!b.Skip)
                CodeVarTx(b.Row, b.Col, Av1Constants.MaxTxSizeRect[b.Size], 0, DepthOf(b.Size, b.TxSize));
        }

        /// <summary>txfm_split flags of an inter block whose transforms are all split <paramref name="target"/> times.</summary>
        private void CodeVarTx(int row, int col, int txSz, int depth, int target)
        {
            var d = _d;
            if (row >= d._fh.MiRows || col >= d._fh.MiCols) return;
            if (txSz != Av1Constants.Tx4x4 && depth != Av1Constants.MaxVarTxDepth)
                _sym.Symbol(TxfmSplitCdf(row, col, txSz), depth < target ? 1 : 0);
            int w4 = Av1Constants.TxWidth[txSz] >> 2, h4 = Av1Constants.TxHeight[txSz] >> 2;
            if (depth < target)
            {
                int sub = Av1Constants.SplitTxSize[txSz];
                for (int i = 0; i < h4; i += Av1Constants.TxHeight[sub] >> 2)
                {
                    for (int j = 0; j < w4; j += Av1Constants.TxWidth[sub] >> 2)
                        CodeVarTx(row + i, col + j, sub, depth + 1, target);
                }
                return;
            }
            // The next flags' contexts read these.
            int w = Math.Min(w4, d._st.MiCols - col);
            for (int r = row; r < Math.Min(row + h4, d._st.MiRows); r++)
                d._st.InterTxSizes.AsSpan(r * d._st.MiCols + col, w).Fill((byte)txSz);
        }

        private Span<ushort> TxfmSplitCdf(int row, int col, int txSz)
        {
            var d = _d;
            int above = d.GetAboveTxWidth(row, col) < Av1Constants.TxWidth[txSz] ? 1 : 0;
            int left = d.GetLeftTxHeight(row, col) < Av1Constants.TxHeight[txSz] ? 1 : 0;
            int size = Math.Min(64, Math.Max(Av1Constants.BlockWidth[d._miSize], Av1Constants.BlockHeight[d._miSize]));
            int maxTxSz = Av1Constants.FindTxSize(size, size);
            int ctx = (Av1Constants.TxSizeSqrUp[txSz] != maxTxSz ? 3 : 0) + (Av1Constants.TxSizes - 1 - maxTxSz) * 6 + above + left;
            return d._cdf.TxfmSplit.AsSpan(ctx * 3, 3);
        }

        private void CodeResidual(Av1BlockChoice b)
        {
            int index = 0;
            if (b.IsInter && !_lossless)
                CodeTransformTree(b, b.Row, b.Col, Av1Constants.MaxTxSizeRect[b.Size], ref index);
            else
                CodePlane(b, 0, _lossless ? Av1Constants.Tx4x4 : b.TxSize, ref index);
            if (!_d._hasChroma) return;
            for (int plane = 1; plane < 3; plane++)
                CodePlane(b, plane, _lossless ? Av1Constants.Tx4x4 : _d.GetTxSize(plane, b.TxSize), ref index);
        }

        /// <summary>The luma transforms of an inter block: §5.11.36's recursion, split evenly down to the chosen size.</summary>
        private void CodeTransformTree(Av1BlockChoice b, int row, int col, int txSz, ref int index)
        {
            if (row >= _d._fh.MiRows || col >= _d._fh.MiCols) return;
            if (txSz == b.TxSize)
            {
                CodeTransformBlock(b, 0, col - b.Col, row - b.Row, txSz, index++);
                return;
            }
            int sub = Av1Constants.SplitTxSize[txSz];
            for (int i = 0; i < Av1Constants.TxHeight[txSz] >> 2; i += Av1Constants.TxHeight[sub] >> 2)
            {
                for (int j = 0; j < Av1Constants.TxWidth[txSz] >> 2; j += Av1Constants.TxWidth[sub] >> 2)
                    CodeTransformTree(b, row + i, col + j, sub, ref index);
            }
        }

        private void CodePlane(Av1BlockChoice b, int plane, int txSz, ref int index)
        {
            int size = _d.GetPlaneResidualSize(b.Size, plane);
            for (int y = 0; y < Av1Constants.Num4x4BlocksHigh[size]; y += Av1Constants.TxHeight[txSz] >> 2)
            {
                for (int x = 0; x < Av1Constants.Num4x4BlocksWide[size]; x += Av1Constants.TxWidth[txSz] >> 2)
                    CodeTransformBlock(b, plane, x, y, txSz, index++);
            }
        }

        /// <summary>Predicts, transforms, writes and reconstructs one transform block at (x, y) in 4x4 units of its plane's block.</summary>
        private void CodeTransformBlock(Av1BlockChoice b, int plane, int x, int y, int txSz, int index)
        {
            var d = _d;
            int subX = plane > 0 ? d._seq.SubsamplingX : 0, subY = plane > 0 ? d._seq.SubsamplingY : 0;
            int startX = ((b.Col >> subX) + x) * 4, startY = ((b.Row >> subY) + y) * 4;
            if (startX >= (d._fh.MiCols * 4) >> subX || startY >= (d._fh.MiRows * 4) >> subY) return;
            int w4 = Av1Constants.TxWidth[txSz] >> 2, h4 = Av1Constants.TxHeight[txSz] >> 2;
            if (!b.IsInter)
                PredictIntra(plane, startX, startY, x, y, txSz);
            if (!b.Skip)
            {
                int txType = Av1Constants.DctDct;
                if (plane == 0)
                    txType = _lossless ? Av1Constants.DctDct : b.TxTypes[index];
                else if (!_lossless)
                    txType = d.ComputeTxType(plane, txSz, startX >> 2, startY >> 2);
                TransformAndQuantize(plane, startX, startY, txSz, txType, out int eob);
                WriteCoefficients(plane, startX >> 2, startY >> 2, txSz, txType, eob);
                Reconstruct(plane, startX, startY, txSz, txType, eob);
            }

            // What TransformBlock leaves behind for the loop filter and the intra edges.
            var st = d._st;
            int cols = st.LfTxCols[plane], rows = st.LoopfilterTxSizes[plane].Length / cols;
            for (int i = 0; i < Math.Min(h4, rows - (startY >> 2)); i++)
                st.LoopfilterTxSizes[plane].AsSpan(((startY >> 2) + i) * cols + (startX >> 2), Math.Min(w4, cols - (startX >> 2))).Fill((byte)txSz);
            MarkDecoded(plane, startX >> 2, startY >> 2, w4, h4);
        }

        private void MarkDecoded(int plane, int x4, int y4, int w4, int h4)
        {
            int subX = plane > 0 ? _d._seq.SubsamplingX : 0, subY = plane > 0 ? _d._seq.SubsamplingY : 0;
            int bdR = y4 & (15 >> subY), bdC = x4 & (15 >> subX);
            for (int i = 0; i < h4; i++)
                _d._blockDecoded[plane].AsSpan((bdR + i + 1) * BdStride + bdC + 1, w4).Fill(true);
        }

        /// <summary>The intra prediction of the loaded block for one transform block, as TransformBlock makes it.</summary>
        private void PredictIntra(int plane, int startX, int startY, int x, int y, int txSz)
        {
            var d = _d;
            int subX = plane > 0 ? d._seq.SubsamplingX : 0, subY = plane > 0 ? d._seq.SubsamplingY : 0;
            int w4 = Av1Constants.TxWidth[txSz] >> 2, h4 = Av1Constants.TxHeight[txSz] >> 2;
            if (plane == 0)
            {
                d._maxLumaW = startX + w4 * 4;
                d._maxLumaH = startY + h4 * 4;
            }
            if ((plane == 0 ? d._paletteSizeY : d._paletteSizeUv) > 0)
            {
                d._px.PredictPalette(plane, startX, startY, x, y, txSz, plane == 0 ? d._curPalY : plane == 1 ? d._curPalU : d._curPalV,
                    plane == 0 ? d._colorMapY : d._colorMapUv, 64);
                return;
            }
            bool cfl = plane > 0 && d._uvMode == Av1Constants.UvCflPred;
            bool[] decoded = d._blockDecoded[plane];
            int bdY = (startY >> 2) & (15 >> subY), bdX = (startX >> 2) & (15 >> subX);
            d._px.PredictIntra(plane, d._seq.BitDepth, d._seq.EnableIntraEdgeFilter, startX, startY,
                (plane == 0 ? d._availL : d._availLChroma) || x > 0,
                (plane == 0 ? d._availU : d._availUChroma) || y > 0,
                decoded[bdY * BdStride + bdX + w4 + 1],
                decoded[(bdY + h4 + 1) * BdStride + bdX],
                plane == 0 ? d._yMode : cfl ? Av1Constants.DcPred : d._uvMode,
                plane == 0 ? d._angleDeltaY : d._angleDeltaUv,
                plane == 0 && d._useFilterIntra, d._filterIntraMode, d.GetIntraFilterType(plane),
                Av1Constants.TxWidthLog2[txSz], Av1Constants.TxHeightLog2[txSz],
                ((d._fh.MiCols * 4) >> subX) - 1, ((d._fh.MiRows * 4) >> subY) - 1);
            if (cfl)
            {
                d._px.PredictChromaFromLuma(plane, d._seq.BitDepth, subX, subY, startX, startY, txSz,
                    plane == 1 ? d._cflAlphaU : d._cflAlphaV, d._maxLumaW, d._maxLumaH);
            }
        }

        private void Reconstruct(int plane, int startX, int startY, int txSz, int txType, int eob)
        {
            if (eob > 0)
            {
                _d._px.Reconstruct(_d._fh, _d._seq.BitDepth, plane, 0, _d._currentQIndex, txSz, txType, _level, eob,
                    startX, startY, _d._dequant, _d._residual);
            }
        }

        /// <summary>The mirror image of DecodeCoeffs for the levels in <see cref="_level"/>.</summary>
        private void WriteCoefficients(int plane, int x4, int y4, int txSz, int txType, int eob)
        {
            var d = _d;
            var cdf = d._cdf;
            int w4 = Av1Constants.TxWidth[txSz] >> 2, h4 = Av1Constants.TxHeight[txSz] >> 2;
            int txSzCtx = (Av1Constants.TxSizeSqr[txSz] + Av1Constants.TxSizeSqrUp[txSz] + 1) >> 1;
            int ptype = plane > 0 ? 1 : 0;
            int skipCtx = d.GetAllZeroCtx(plane, txSz, x4, y4, w4, h4);
            _sym.Symbol(cdf.TxbSkip.AsSpan((txSzCtx * 13 + skipCtx) * 3, 3), eob == 0 ? 1 : 0);
            if (eob == 0)
            {
                if (plane == 0)
                    d.FillTxTypes(x4, y4, txSz, Av1Constants.DctDct);
                FillCoefficientContexts(plane, x4, y4, w4, h4, 0, 0);
                return;
            }
            if (plane == 0)
            {
                if (TxTypeCdf(txSz, txType, out int symbol) is { IsEmpty: false } typeCdf)
                    _sym.Symbol(typeCdf, symbol);
                d.FillTxTypes(x4, y4, txSz, (byte)txType);
            }

            int txClass = Av1Constants.GetTxClass(txType);
            WriteEob(eob, txSz, txSzCtx, ptype, txClass == Av1Constants.TxClass2D ? 0 : 1);

            int adj = Av1Constants.AdjustedTxSize[txSz];
            int bwl = Av1Constants.TxWidthLog2[adj], adjH = Av1Constants.TxHeight[adj];
            int stride = (1 << bwl) + 4;
            uint[] info = GetCoeffInfo(txSz, txClass, GetScan(txSz, txType));
            Array.Clear(_lv, 0, (adjH + 4) * stride);
            NeighbourOffsets(txClass, stride, out int n1, out int n2, out int n3, out int n4);
            int cbBase = (txSzCtx * 2 + ptype) * 42, brBase = (Math.Min(txSzCtx, 3) * 2 + ptype) * 21;
            for (int c = eob - 1; c >= 0; c--)
            {
                uint e = info[c];
                int level = Math.Abs(_level[e & 1023]);
                int at = (int)(e >> 10) & 2047;
                int sum3 = _lv[at + 1] + _lv[at + n1] + _lv[at + n2];
                if (c == eob - 1)
                {
                    int eobCtx = EobBaseContext(c, adjH << bwl);
                    _sym.Symbol(cdf.CoeffBaseEob.AsSpan(((txSzCtx * 2 + ptype) * 4 + eobCtx) * 4, 4), Math.Min(level, 3) - 1);
                }
                else
                {
                    int ctx = (e & 1u << 31) != 0 ? 0 : MagCtxTable[(sum3 + _lv[at + n3] + _lv[at + n4]) & 15] + (int)((e >> 21) & 63);
                    _sym.Symbol(cdf.CoeffBase.AsSpan((cbBase + ctx) * 5, 5), Math.Min(level, 3));
                }
                if (level > 2)
                {
                    var br = cdf.CoeffBr.AsSpan((brBase + BrMagTable[(sum3 >> 4) & 63] + (int)((e >> 27) & 15)) * 5, 5);
                    int rest = Math.Min(level, 15) - 3;
                    for (int i = 0; i < 4; i++)
                    {
                        int s = Math.Min(rest, 3);
                        _sym.Symbol(br, s);
                        rest -= s;
                        if (s < 3) break;
                    }
                }
                _lv[at] = LevelByteTable[Math.Min(level, 15)];
            }

            int cul = 0, dcCategory = 0;
            for (int c = 0; c < eob; c++)
            {
                int v = _level[info[c] & 1023];
                if (v == 0) continue;
                int sign = v < 0 ? 1 : 0;
                int level = Math.Abs(v);
                if (c == 0)
                {
                    _sym.Symbol(cdf.DcSign.AsSpan((ptype * 3 + d.GetDcSignCtx(plane, x4, y4, w4, h4)) * 3, 3), sign);
                    dcCategory = sign != 0 ? 1 : 2;
                }
                else
                {
                    _sym.Bool(sign);
                }
                if (level > 14)
                    _sym.Golomb(level - 14);
                cul += level;
            }
            FillCoefficientContexts(plane, x4, y4, w4, h4, Math.Min(63, cul), dcCategory);
        }

        private void FillCoefficientContexts(int plane, int x4, int y4, int w4, int h4, int level, int dcCategory)
        {
            FillContext(_d._aboveLevelContext[plane], x4, w4, (byte)level);
            FillContext(_d._aboveDcContext[plane], x4, w4, (byte)dcCategory);
            FillContext(_d._leftLevelContext[plane], y4, h4, (byte)level);
            FillContext(_d._leftDcContext[plane], y4, h4, (byte)dcCategory);
        }

        private static int EobBaseContext(int c, int count) => c == 0 ? 0 : c <= count >> 3 ? 1 : c <= count >> 2 ? 2 : 3;

        private static void NeighbourOffsets(int txClass, int stride, out int n1, out int n2, out int n3, out int n4)
        {
            n1 = stride;
            if (txClass == Av1Constants.TxClass2D) (n2, n3, n4) = (stride + 1, 2, 2 * stride);
            else if (txClass == Av1Constants.TxClassVert) (n2, n3, n4) = (2 * stride, 3 * stride, 4 * stride);
            else (n2, n3, n4) = (2, 3, 4);
        }

        private Span<ushort> EobCdf(int multiSize, int ptype, int ctx) => multiSize switch
        {
            0 => _d._cdf.EobPt16.AsSpan((ptype * 2 + ctx) * 6, 6),
            1 => _d._cdf.EobPt32.AsSpan((ptype * 2 + ctx) * 7, 7),
            2 => _d._cdf.EobPt64.AsSpan((ptype * 2 + ctx) * 8, 8),
            3 => _d._cdf.EobPt128.AsSpan((ptype * 2 + ctx) * 9, 9),
            4 => _d._cdf.EobPt256.AsSpan((ptype * 2 + ctx) * 10, 10),
            5 => _d._cdf.EobPt512.AsSpan(ptype * 11, 11),
            _ => _d._cdf.EobPt1024.AsSpan(ptype * 12, 12),
        };

        private static int EobMultiSize(int txSz) => Math.Min(Av1Constants.TxWidthLog2[txSz], 5) + Math.Min(Av1Constants.TxHeightLog2[txSz], 5) - 4;

        private void WriteEob(int eob, int txSz, int txSzCtx, int ptype, int ctx)
        {
            // eobPt 1 and 2 name eob 1 and 2; above, eob is (1 << (eobPt - 2)) + 1 plus eobPt - 2 extra bits.
            int eobPt = eob < 2 ? 1 : Av1Constants.FloorLog2(eob - 1) + 2;
            _sym.Symbol(EobCdf(EobMultiSize(txSz), ptype, ctx), eobPt - 1);
            int shift = eobPt - 3;
            if (shift < 0) return;
            int extra = eob - (1 << (eobPt - 2)) - 1;
            _sym.Symbol(_d._cdf.EobExtra.AsSpan(((txSzCtx * 2 + ptype) * 9 + shift) * 3, 3), extra >> shift);
            _sym.Literal(extra & ((1 << shift) - 1), shift);
        }

        /// <summary>The CDF and symbol that code a luma transform type, or an empty span when the block's set has only the DCT.</summary>
        private Span<ushort> TxTypeCdf(int txSz, int txType, out int symbol)
        {
            var d = _d;
            symbol = 0;
            int set = d.GetTxSet(txSz);
            if (set == Av1Constants.TxSetDctOnly || d._fh.BaseQIdx == 0) return default;
            int sqr = Av1Constants.TxSizeSqr[txSz];
            symbol = Array.IndexOf(TypesOf(set), txType);
            if (d._isInter)
            {
                return set == Av1Constants.TxSetInter1 ? d._cdf.InterTxTypeSet1.AsSpan(sqr * 17, 17)
                    : set == Av1Constants.TxSetInter2 ? d._cdf.InterTxTypeSet2
                    : d._cdf.InterTxTypeSet3.AsSpan(sqr * 3, 3);
            }
            int dir = d._useFilterIntra ? Av1Constants.FilterIntraModeToIntraDir[d._filterIntraMode] : d._yMode;
            return set == Av1Constants.TxSetIntra1
                ? d._cdf.IntraTxTypeSet1.AsSpan((sqr * 13 + dir) * 8, 8)
                : d._cdf.IntraTxTypeSet2.AsSpan((sqr * 13 + dir) * 6, 6);
        }

        /// <summary>A set's transform types in symbol order.</summary>
        private static int[] TypesOf(int set) => set switch
        {
            Av1Constants.TxSetIntra1 => Av1Constants.TxTypeIntraInvSet1,
            Av1Constants.TxSetIntra2 => Av1Constants.TxTypeIntraInvSet2,
            Av1Constants.TxSetInter1 => Av1Constants.TxTypeInterInvSet1,
            Av1Constants.TxSetInter2 => Av1Constants.TxTypeInterInvSet2,
            Av1Constants.TxSetInter3 => Av1Constants.TxTypeInterInvSet3,
            _ => s_dctOnly,
        };

        private static readonly int[] s_dctOnly = [Av1Constants.DctDct];
    }
}
