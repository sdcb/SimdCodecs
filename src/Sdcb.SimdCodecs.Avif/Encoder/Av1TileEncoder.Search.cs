using System.Runtime.CompilerServices;

namespace Sdcb.SimdCodecs.Avif.Av1;

internal sealed partial class Av1TileDecoder
{
    internal sealed partial class Encoder
    {
        // ----- Symbol costs, in 1/512 bit -----

        private const int BitCost = 512;

        /// <summary>-log2(p / 1024) in 1/512 bit.</summary>
        private static readonly ushort[] s_cost = [.. Enumerable.Range(0, 1025).Select(p => (ushort)Math.Round(-512 * Math.Log2(Math.Max(p, 0.5) / 1024)))];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Cost(ReadOnlySpan<ushort> cdf, int symbol) =>
            s_cost[(cdf[symbol] - (symbol > 0 ? cdf[symbol - 1] : 0)) >> 5];

        // Coefficient costs of the superblock's CDFs: coeff_base by context and level (0 .. 3), and coeff_br by context and
        // how far the level goes past 3 (0 .. 12), every escape symbol included.
        private readonly int[] _baseCost = new int[5 * 2 * 42 * 4];
        private readonly int[] _brCost = new int[4 * 2 * 21 * 13];

        private void BuildCosts()
        {
            ushort[] cb = _d._cdf.CoeffBase, br = _d._cdf.CoeffBr;
            for (int ctx = 0; ctx < _baseCost.Length / 4; ctx++)
            {
                var cdf = cb.AsSpan(ctx * 5, 5);
                for (int l = 0; l < 4; l++)
                    _baseCost[ctx * 4 + l] = Cost(cdf, l);
            }
            for (int ctx = 0; ctx < _brCost.Length / 13; ctx++)
            {
                var cdf = br.AsSpan(ctx * 5, 5);
                int escape = Cost(cdf, 3), sum = 0;
                for (int l = 0; l < 12; l++)
                {
                    _brCost[ctx * 13 + l] = sum + Cost(cdf, l % 3);
                    if (l % 3 == 2) sum += escape;
                }
                _brCost[ctx * 13 + 12] = sum;
            }
        }

        /// <summary>The bits of a level past coeff_base: coeff_br, and the Golomb code from 15.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int HighCost(int brCtx, int level)
        {
            int cost = _brCost[brCtx * 13 + Math.Min(level, 15) - 3];
            if (level > 14)
                cost += (2 * Av1Constants.FloorLog2(level - 14) + 1) * BitCost;
            return cost;
        }

        private int EobCost(int eob, int txSz, int txSzCtx, int ptype, int ctx)
        {
            int eobPt = eob < 2 ? 1 : Av1Constants.FloorLog2(eob - 1) + 2;
            int cost = Cost(EobCdf(EobMultiSize(txSz), ptype, ctx), eobPt - 1);
            int shift = eobPt - 3;
            if (shift < 0) return cost;
            int extra = eob - (1 << (eobPt - 2)) - 1;
            return cost + Cost(_d._cdf.EobExtra.AsSpan(((txSzCtx * 2 + ptype) * 9 + shift) * 3, 3), extra >> shift) + shift * BitCost;
        }

        // ----- Transform, quantization and the levels' rate-distortion choice -----

        private int DcStep(int plane) => Av1Transform.GetDcQuant(_d._fh, _d._seq.BitDepth, plane, 0, _d._currentQIndex);
        private int AcStep(int plane) => Av1Transform.GetAcQuant(_d._fh, _d._seq.BitDepth, plane, 0, _d._currentQIndex);

        /// <summary>
        /// Transforms and quantizes the residual of the predicted block at (startX, startY) into <see cref="_level"/>;
        /// returns its rate-distortion cost, the transform type's bits included.
        /// </summary>
        private double TransformAndQuantize(int plane, int startX, int startY, int txSz, int txType, out int eob)
        {
            int w = Av1Constants.TxWidth[txSz], h = Av1Constants.TxHeight[txSz];
            if (_lossless)
            {
                Span<int> residual = stackalloc int[16];
                _pixels.Residual(plane, startX, startY, 4, 4, residual);
                Av1ForwardTransform.ForwardWht(residual, _level);
                for (int i = 0; i < 16; i++)
                    _coef[i] = _level[i];
                return ChooseLevels(plane, startX >> 2, startY >> 2, txSz, txType, 1, 1, 0, out eob);
            }
            _pixels.Residual(plane, startX, startY, w, h, _residual);
            double energy = Energy(_residual, w * h);
            return QuantizeResidual(plane, startX, startY, txSz, txType, energy, out eob);
        }

        private static double Energy(float[] residual, int n)
        {
            // Whole numbers: exact in a double whatever the order of the sum.
            double sum = 0;
            for (int i = 0; i < n; i++)
                sum += (double)residual[i] * residual[i];
            return sum;
        }

        private double QuantizeResidual(int plane, int startX, int startY, int txSz, int txType, double energy, out int eob)
        {
            Av1ForwardTransform.Forward(_residual, _coef, txSz, txType);
            float denominator = 8 / Av1ForwardTransform.CoefficientScale(txSz);
            float dc = DcStep(plane) / denominator, ac = AcStep(plane) / denominator;
            int n = Math.Min(Av1Constants.TxWidth[txSz], 32) * Math.Min(Av1Constants.TxHeight[txSz], 32);
            float round = _search.Rdoq ? 0.5f : _d._isInter ? 0.3f : 0.38f;
            if (!Av1ForwardTransform.Quantize(_coef, _level, n, 1 / dc, 1 / ac, round))
            {
                eob = 0;
                return energy + _lambdaUnit * ZeroBlockCost(plane, startX >> 2, startY >> 2, txSz);
            }
            return ChooseLevels(plane, startX >> 2, startY >> 2, txSz, txType, dc, ac, energy, out eob);
        }

        private int ZeroBlockCost(int plane, int x4, int y4, int txSz)
        {
            int txSzCtx = (Av1Constants.TxSizeSqr[txSz] + Av1Constants.TxSizeSqrUp[txSz] + 1) >> 1;
            int ctx = _d.GetAllZeroCtx(plane, txSz, x4, y4, Av1Constants.TxWidth[txSz] >> 2, Av1Constants.TxHeight[txSz] >> 2);
            return Cost(_d._cdf.TxbSkip.AsSpan((txSzCtx * 13 + ctx) * 3, 3), 1);
        }

        /// <summary>
        /// Walks the quantized levels from the last coefficient to the first as they are coded, with the contexts the
        /// levels chosen so far give, and picks each level (it or one less) and the end of the block by cost, or none at
        /// all. Without <see cref="Av1Search.Rdoq"/> it only adds up the cost. <paramref name="energy"/> is the squared
        /// error of coding nothing.
        /// </summary>
        [SkipLocalsInit]
        private double ChooseLevels(int plane, int x4, int y4, int txSz, int txType, float dcStep, float acStep, double energy, out int eob)
        {
            var d = _d;
            int txSzCtx = (Av1Constants.TxSizeSqr[txSz] + Av1Constants.TxSizeSqrUp[txSz] + 1) >> 1;
            int ptype = plane > 0 ? 1 : 0;
            int w4 = Av1Constants.TxWidth[txSz] >> 2, h4 = Av1Constants.TxHeight[txSz] >> 2;
            int txClass = Av1Constants.GetTxClass(txType);
            uint[] info = GetCoeffInfo(txSz, txClass, GetScan(txSz, txType));
            int[] level = _level;
            float[] coef = _coef;
            int last = info.Length - 1;
            while (last >= 0 && level[info[last] & 1023] == 0)
                last--;

            var skipCdf = d._cdf.TxbSkip.AsSpan((txSzCtx * 13 + d.GetAllZeroCtx(plane, txSz, x4, y4, w4, h4)) * 3, 3);
            double zero = energy + _lambdaUnit * Cost(skipCdf, 1);
            if (last < 0)
            {
                eob = 0;
                return zero;
            }

            bool lossless = _lossless, rdoq = _search.Rdoq && !lossless;
            int adj = Av1Constants.AdjustedTxSize[txSz];
            int bwl = Av1Constants.TxWidthLog2[adj], adjH = Av1Constants.TxHeight[adj], count = adjH << bwl;
            int stride = (1 << bwl) + 4;
            byte[] lv = _lv;
            Array.Clear(lv, 0, (adjH + 4) * stride);
            NeighbourOffsets(txClass, stride, out int n1, out int n2, out int n3, out int n4);
            int cbBase = (txSzCtx * 2 + ptype) * 42, brBase = (Math.Min(txSzCtx, 3) * 2 + ptype) * 21;
            int eobCtx = txClass == Av1Constants.TxClass2D ? 0 : 1;

            // Work in the coefficients' scale: one 1/512 bit is worth lambda / 512 times the scale squared.
            float scale = lossless ? 1 : Av1ForwardTransform.CoefficientScale(txSz);
            float unit = (float)(_lambdaUnit * scale * scale);
            var dcSign = d._cdf.DcSign.AsSpan((ptype * 3 + d.GetDcSignCtx(plane, x4, y4, w4, h4)) * 3, 3);
            var eobBase = d._cdf.CoeffBaseEob.AsSpan((txSzCtx * 2 + ptype) * 16, 16);

            double tail = double.PositiveInfinity; // cost of the coefficients from c up, less the error of dropping them
            int end = 0;
            for (int c = last; c >= 0; c--)
            {
                uint e = info[c];
                int pos = (int)(e & 1023), at = (int)(e >> 10) & 2047;
                int l = Math.Abs(level[pos]);
                float a = MathF.Abs(coef[pos]), step = pos == 0 ? dcStep : acStep;
                int sign = l == 0 ? 0 : pos == 0 ? Cost(dcSign, coef[pos] < 0 ? 1 : 0) : BitCost;

                double keep = double.PositiveInfinity;
                int keepLevel = 0;
                if (end > 0)
                {
                    int sum3 = lv[at + 1] + lv[at + n1] + lv[at + n2];
                    int ctx = cbBase + ((e & 1u << 31) != 0 ? 0 : MagCtxTable[(sum3 + lv[at + n3] + lv[at + n4]) & 15] + (int)((e >> 21) & 63));
                    int brCtx = brBase + BrMagTable[(sum3 >> 4) & 63] + (int)((e >> 27) & 15);
                    for (int v = l, stop = rdoq ? Math.Max(0, l - 1) : l; v >= stop; v--)
                    {
                        int bits = _baseCost[ctx * 4 + Math.Min(v, 3)] + (v == 0 ? 0 : sign) + (v > 2 ? HighCost(brCtx, v) : 0);
                        float error = a - v * step;
                        float cost = (lossless ? 0 : error * error - a * a) + unit * bits;
                        if (cost < keep)
                        {
                            keep = cost;
                            keepLevel = v;
                        }
                    }
                    keep += tail;
                }

                double start = double.PositiveInfinity;
                int startLevel = 0;
                if (l > 0 && (end == 0 || rdoq))
                {
                    int bits0 = EobCost(c + 1, txSz, txSzCtx, ptype, eobCtx) + sign;
                    var cdf = eobBase.Slice(EobBaseContext(c, count) * 4, 4);
                    int brCtx = brBase + (int)((e >> 27) & 15);
                    for (int v = l, stop = rdoq ? Math.Max(1, l - 1) : l; v >= stop; v--)
                    {
                        int bits = bits0 + Cost(cdf, Math.Min(v, 3) - 1) + (v > 2 ? HighCost(brCtx, v) : 0);
                        float error = a - v * step;
                        float cost = (lossless ? 0 : error * error - a * a) + unit * bits;
                        if (cost < start)
                        {
                            start = cost;
                            startLevel = v;
                        }
                    }
                }

                int chosen;
                if (start < keep)
                {
                    for (int i = c + 1; i < end; i++)
                    {
                        uint f = info[i];
                        level[f & 1023] = 0;
                        lv[(f >> 10) & 2047] = 0;
                    }
                    end = c + 1;
                    tail = start;
                    chosen = startLevel;
                }
                else
                {
                    tail = keep;
                    chosen = keepLevel;
                }
                level[pos] = coef[pos] < 0 ? -chosen : chosen;
                lv[at] = LevelByteTable[Math.Min(chosen, 15)];
            }

            int side = Cost(skipCdf, 0);
            if (plane == 0 && TxTypeCdf(txSz, txType, out int symbol) is { IsEmpty: false } typeCdf)
                side += Cost(typeCdf, symbol);
            double cost2 = energy + tail / (scale * scale) + _lambdaUnit * side;
            if (rdoq && zero <= cost2)
            {
                Array.Clear(level, 0, count);
                eob = 0;
                return zero;
            }
            eob = end;
            return cost2;
        }

        /// <summary>The coefficient contexts a transform block leaves behind, from the levels in <see cref="_level"/>.</summary>
        private void UpdateContexts(int plane, int x4, int y4, int txSz, int eob)
        {
            int cul = 0;
            if (eob > 0)
            {
                int n = Math.Min(Av1Constants.TxWidth[txSz], 32) * Math.Min(Av1Constants.TxHeight[txSz], 32);
                for (int i = 0; i < n && cul < 63; i++)
                    cul += Math.Abs(_level[i]);
            }
            int dc = eob == 0 || _level[0] == 0 ? 0 : _level[0] < 0 ? 1 : 2;
            FillCoefficientContexts(plane, x4, y4, Av1Constants.TxWidth[txSz] >> 2, Av1Constants.TxHeight[txSz] >> 2, Math.Min(63, cul), dc);
        }

        // ----- Saved state of a region -----

        private sealed class RegionSave
        {
            internal readonly ushort[] Pixels = new ushort[64 * 64 * 3];
            internal readonly byte[] Before = new byte[16 * 4 * 3];
            internal readonly byte[] After = new byte[16 * 4 * 3];
        }

        private readonly RegionSave[] _saves = new RegionSave[6]; // one per block size from 64x64 to 4x4, and the blocks' own
        private readonly byte[] _superblockContexts = new byte[16 * 4 * 3];

        /// <summary>Copies the coefficient contexts beside a region out (or back, see <see cref="RestoreContexts"/>).</summary>
        private void SaveContexts(byte[] save, int r, int c, int size) => MoveContexts(save, r, c, size, 0, _planes, save: true);
        private void RestoreContexts(byte[] save, int r, int c, int size) => MoveContexts(save, r, c, size, 0, _planes, save: false);

        private void MoveContexts(byte[] buffer, int r, int c, int size, int firstPlane, int planes, bool save)
        {
            var d = _d;
            for (int p = firstPlane; p < planes; p++)
            {
                int subX = p > 0 ? d._seq.SubsamplingX : 0, subY = p > 0 ? d._seq.SubsamplingY : 0;
                int x = c >> subX, y = r >> subY;
                int w = Math.Max(1, Av1Constants.Num4x4BlocksWide[size] >> subX), h = Math.Max(1, Av1Constants.Num4x4BlocksHigh[size] >> subY);
                int at = p * 64;
                Move(d._aboveLevelContext[p], x, w, buffer, at, save);
                Move(d._aboveDcContext[p], x, w, buffer, at + 16, save);
                Move(d._leftLevelContext[p], y, h, buffer, at + 32, save);
                Move(d._leftDcContext[p], y, h, buffer, at + 48, save);
            }

            static void Move(byte[] context, int start, int n, byte[] buffer, int at, bool save)
            {
                if (save)
                    context.AsSpan(start, n).CopyTo(buffer.AsSpan(at));
                else
                    buffer.AsSpan(at, n).CopyTo(context.AsSpan(start));
            }
        }

        private void MovePixels(ushort[] buffer, int r, int c, int size, int firstPlane, int planes, bool save)
        {
            for (int p = firstPlane; p < planes; p++)
            {
                PlaneRectangle(p, r, c, size, out int x, out int y, out int w, out int h);
                if (save)
                    _pixels.Save(p, x, y, w, h, buffer, p * 4096);
                else
                    _pixels.Restore(p, x, y, w, h, buffer, p * 4096);
            }
        }

        /// <summary>A block's samples in a plane; a chroma block smaller than 4 samples stands for the 4 its last luma block codes.</summary>
        private void PlaneRectangle(int plane, int r, int c, int size, out int x, out int y, out int w, out int h)
        {
            int subX = plane > 0 ? _d._seq.SubsamplingX : 0, subY = plane > 0 ? _d._seq.SubsamplingY : 0;
            x = (c >> subX) * 4;
            y = (r >> subY) * 4;
            w = Math.Max(4, Av1Constants.BlockWidth[size] >> subX);
            h = Math.Max(4, Av1Constants.BlockHeight[size] >> subY);
        }

        /// <summary>Marks a region as not yet coded, as it was before the first candidate was tried on it.</summary>
        private void ForgetRegion(int r, int c, int size, bool decoded)
        {
            var d = _d;
            for (int p = 0; p < _planes; p++)
            {
                int subX = p > 0 ? d._seq.SubsamplingX : 0, subY = p > 0 ? d._seq.SubsamplingY : 0;
                int w = Math.Max(1, Av1Constants.Num4x4BlocksWide[size] >> subX), h = Math.Max(1, Av1Constants.Num4x4BlocksHigh[size] >> subY);
                int y = (r & 15) >> subY, x = (c & 15) >> subX;
                for (int i = 0; i < h; i++)
                    d._blockDecoded[p].AsSpan((y + i + 1) * BdStride + x + 1, w).Fill(decoded);
            }
            if (!decoded)
                ForgetReferences(r, c, size);
        }

        private void ForgetReferences(int r, int c, int size)
        {
            var st = _d._st;
            if (_d._fh.FrameIsIntra) return;
            int w = Math.Min(Av1Constants.Num4x4BlocksWide[size], st.MiCols - c);
            for (int i = r; i < Math.Min(r + Av1Constants.Num4x4BlocksHigh[size], st.MiRows); i++)
                st.RefFrames.AsSpan((i * st.MiCols + c) * 2, w * 2).Fill(Av1Constants.NoneFrame);
        }

        // ----- Partition search -----

        private static readonly int[] s_partitionOrder =
        [
            Av1Constants.PartitionNone, Av1Constants.PartitionSplit, Av1Constants.PartitionHorz, Av1Constants.PartitionVert,
            Av1Constants.PartitionHorzA, Av1Constants.PartitionHorzB, Av1Constants.PartitionVertA, Av1Constants.PartitionVertB,
            Av1Constants.PartitionHorz4, Av1Constants.PartitionVert4,
        ];

        /// <summary>
        /// Finds the cheapest partition of a square region and leaves its reconstruction and contexts in place. Returns its
        /// cost, or infinity once it is known to exceed <paramref name="limit"/> (the region is then left undefined).
        /// </summary>
        private double SearchPartition(int r, int c, int size, int depth, double limit, out Av1PartitionNode? best)
        {
            var d = _d;
            best = null;
            if (r >= d._fh.MiRows || c >= d._fh.MiCols)
                return 0;

            int half = Av1Constants.Num4x4BlocksWide[size] >> 1, quarter = half >> 1;
            bool hasRows = r + half < d._fh.MiRows, hasCols = c + half < d._fh.MiCols;
            var cdf = size >= Av1Constants.Block8x8 ? d.GetPartitionCdf(r, c, size, d.IsInside(r - 1, c), d.IsInside(r, c - 1)) : default;
            var save = _saves[depth];
            SaveContexts(save.Before, r, c, size);

            double bestCost = limit;
            bool inPlace = false;
            int forced = _random is null ? -1 : RandomPartition(size, hasRows, hasCols);
            bool smooth = false;
            Span<(int R, int C, int Size)> parts = stackalloc (int, int, int)[4];
            foreach (int partition in s_partitionOrder)
            {
                if (!PartitionAllowed(size, partition, hasRows, hasCols)) continue;
                if (forced >= 0 ? partition != forced : !WorthTrying(size, partition, hasRows && hasCols, best, smooth)) continue;

                double cost = 0;
                if (size >= Av1Constants.Block8x8)
                {
                    if (hasRows && hasCols)
                        cost = _lambdaUnit * Cost(cdf, partition);
                    else if (hasRows || hasCols)
                        cost = _lambdaUnit * s_cost[Math.Clamp(partition == Av1Constants.PartitionSplit ? SplitProbability(cdf, size, hasCols) : 32768 - SplitProbability(cdf, size, hasCols), 0, 32768) >> 5];
                }
                if (cost >= bestCost) continue;

                RestoreContexts(save.Before, r, c, size);
                ForgetRegion(r, c, size, decoded: false);
                inPlace = false;
                var node = new Av1PartitionNode { Partition = partition };
                int sub = Av1Constants.PartitionSubsize(partition, size);
                if (partition == Av1Constants.PartitionSplit && sub >= Av1Constants.Block8x8)
                {
                    node.Children = new Av1PartitionNode?[4];
                    for (int i = 0; i < 4 && cost < bestCost; i++)
                        cost += SearchPartition(r + (i >> 1) * half, c + (i & 1) * half, sub, depth + 1, bestCost - cost, out node.Children[i]);
                }
                else
                {
                    int split = size >= Av1Constants.Block8x8 ? Av1Constants.PartitionSubsize(Av1Constants.PartitionSplit, size) : size;
                    int n = 0;
                    switch (partition)
                    {
                        case Av1Constants.PartitionNone: parts[n++] = (0, 0, sub); break;
                        case Av1Constants.PartitionHorz: parts[n++] = (0, 0, sub); parts[n++] = (half, 0, sub); break;
                        case Av1Constants.PartitionVert: parts[n++] = (0, 0, sub); parts[n++] = (0, half, sub); break;
                        case Av1Constants.PartitionSplit: parts[n++] = (0, 0, sub); parts[n++] = (0, half, sub); parts[n++] = (half, 0, sub); parts[n++] = (half, half, sub); break;
                        case Av1Constants.PartitionHorzA: parts[n++] = (0, 0, split); parts[n++] = (0, half, split); parts[n++] = (half, 0, sub); break;
                        case Av1Constants.PartitionHorzB: parts[n++] = (0, 0, sub); parts[n++] = (half, 0, split); parts[n++] = (half, half, split); break;
                        case Av1Constants.PartitionVertA: parts[n++] = (0, 0, split); parts[n++] = (half, 0, split); parts[n++] = (0, half, sub); break;
                        case Av1Constants.PartitionVertB: parts[n++] = (0, 0, sub); parts[n++] = (0, half, split); parts[n++] = (half, half, split); break;
                        case Av1Constants.PartitionHorz4: for (int i = 0; i < 4; i++) parts[n++] = (i * quarter, 0, sub); break;
                        default: for (int i = 0; i < 4; i++) parts[n++] = (0, i * quarter, sub); break;
                    }
                    for (int i = 0; i < n && cost < bestCost; i++)
                    {
                        int br = r + parts[i].R, bc = c + parts[i].C;
                        if (br >= d._fh.MiRows || bc >= d._fh.MiCols) continue;
                        cost += SearchBlock(br, bc, parts[i].Size, out var block);
                        node.Blocks.Add(block);
                    }
                }

                if (cost < bestCost)
                {
                    bestCost = cost;
                    best = node;
                    inPlace = true;
                    if (partition == Av1Constants.PartitionNone)
                        smooth = node.Blocks[0].Skip;
                    MovePixels(save.Pixels, r, c, size, 0, _planes, save: true);
                    SaveContexts(save.After, r, c, size);
                }
            }

            if (best is null)
                return double.PositiveInfinity;
            if (!inPlace)
            {
                MovePixels(save.Pixels, r, c, size, 0, _planes, save: false);
                RestoreContexts(save.After, r, c, size);
                ReplayModeInfo(best);
            }
            ForgetRegion(r, c, size, decoded: true);
            return bestCost;
        }

        private void ReplayModeInfo(Av1PartitionNode node)
        {
            foreach (var block in node.Blocks)
            {
                SetBlock(block.Row, block.Col, block.Size);
                Load(block);
                StoreModeInfo();
            }
            if (node.Children is null) return;
            foreach (var child in node.Children)
            {
                if (child is not null)
                    ReplayModeInfo(child);
            }
        }

        /// <summary>What the syntax, the frame's edges and the chroma format let a square block be split into.</summary>
        private bool PartitionAllowed(int size, int partition, bool hasRows, bool hasCols)
        {
            if (size == Av1Constants.Block8x8 && partition > Av1Constants.PartitionSplit) return false;
            if (!hasRows && !hasCols && partition != Av1Constants.PartitionSplit) return false;
            if (!hasRows && hasCols && partition is not (Av1Constants.PartitionHorz or Av1Constants.PartitionSplit)) return false;
            if (hasRows && !hasCols && partition is not (Av1Constants.PartitionVert or Av1Constants.PartitionSplit)) return false;
            int sub = Av1Constants.PartitionSubsize(partition, size);
            return sub != Av1Constants.BlockInvalid && (_planes == 1 || _d.GetPlaneResidualSize(sub, 1) != Av1Constants.BlockInvalid);
        }

        private bool WorthTrying(int size, int partition, bool whole, Av1PartitionNode? best, bool smooth)
        {
            if (!whole) return true; // few choices at the frame's edge, and one of them must be taken
            if (partition == Av1Constants.PartitionNone) return true;
            if (smooth && best is not null) return false; // the whole block already codes without a residual
            int width = Av1Constants.BlockWidth[size];
            if (partition == Av1Constants.PartitionSplit) return width > Math.Max(8, _search.MinBlock) || width == 8 && _search.MinBlock == 4;
            if (partition <= Av1Constants.PartitionVert) return _search.Partitions >= 1 && width > _search.MinBlock;
            if (_search.Partitions < 2) return false;
            // The finer shapes pay off where splitting already did.
            return best is not null && best.Partition != Av1Constants.PartitionNone;
        }

        private int RandomPartition(int size, bool hasRows, bool hasCols)
        {
            while (true)
            {
                int p = _random!.Next(10);
                if (PartitionAllowed(size, p, hasRows, hasCols)) return p;
            }
        }

        // ----- Block search -----

        /// <summary>Finds the cheapest coding of one block and leaves its reconstruction, contexts and mode info in place.</summary>
        private double SearchBlock(int r, int c, int size, out Av1BlockChoice block)
        {
            SetBlock(r, c, size);
            if (!_d._fh.FrameIsIntra)
                LoadNeighbourReferences();
            var save = _saves[5];
            SaveContexts(save.Before, r, c, size);
            double cost = SearchIntra(r, c, size, out block);
            if (!_d._fh.FrameIsIntra)
            {
                cost += _lambdaUnit * Cost(IsInterCdf(), 0);
                cost = SearchInter(r, c, size, cost, ref block);
            }
            Load(block);
            StoreModeInfo();
            return cost;
        }

        private readonly struct Candidate(int mode, int angle, double cost)
        {
            internal readonly int Mode = mode, Angle = angle;
            internal readonly double Cost = cost;
        }

        private readonly Candidate[] _candidates = new Candidate[13 + 8 * 6];
        private readonly byte[] _trialTypes = new byte[16];
        private readonly ushort[] _lumaPixels = new ushort[64 * 64];
        private readonly byte[] _lumaContexts = new byte[16 * 4 * 3];

        private double SearchIntra(int r, int c, int size, out Av1BlockChoice b)
        {
            var d = _d;
            b = new Av1BlockChoice { Row = r, Col = c, Size = size };
            byte[] before = _saves[5].Before;
            d._isInter = false;
            d._refFrame0 = Av1Constants.IntraFrame;
            d._skip = false;
            d._useFilterIntra = false;
            d._filterIntraMode = 0;
            d._paletteSizeY = d._paletteSizeUv = 0;

            var modeCdf = IntraModeCdf();
            int maxTx = _lossless ? Av1Constants.Tx4x4 : Av1Constants.MaxTxSizeRect[size];
            bool angles = size >= Av1Constants.Block8x8;

            // Luma: screen every mode with a Hadamard cost, then code the survivors in full.
            int n = 0;
            for (int mode = 0; mode < Av1Constants.IntraModes; mode++)
            {
                if (_random is null || _random.Next(6) == 0 || mode == 12 && n == 0)
                {
                    int angle = _random is not null && angles && IsDirectionalMode(mode) ? _random.Next(-3, 4) : 0;
                    _candidates[n++] = new(mode, angle, _random is null ? ScreenLuma(mode, angle, modeCdf) : _random.NextDouble());
                }
            }
            Array.Sort(_candidates, 0, n, s_byCost);
            int keep = Math.Min(n, _random is null ? _search.LumaModes : 1);
            if (_search.AngleDeltas && angles && _random is null)
            {
                int shortlisted = keep;
                for (int i = 0; i < shortlisted; i++)
                {
                    var centre = _candidates[i];
                    if (!IsDirectionalMode(centre.Mode)) continue;
                    for (int angle = -3; angle <= 3; angle++)
                    {
                        if (angle != 0)
                            _candidates[n++] = new(centre.Mode, angle, ScreenLuma(centre.Mode, angle, modeCdf));
                    }
                }
                Array.Sort(_candidates, 0, n, s_byCost);
            }

            double best = double.PositiveInfinity;
            for (int i = 0; i < keep; i++)
            {
                var candidate = _candidates[i];
                // A candidate far behind in the screening does not win in full.
                if (i > 0 && candidate.Cost > _candidates[0].Cost * 1.25) break;
                d._yMode = candidate.Mode;
                d._angleDeltaY = candidate.Angle;
                TryLuma(b, maxTx, _search.TxTypes == 2 ? 1 : 0, before, ref best);
            }

            if (!_lossless)
            {
                // The winner again with every transform type, and with its transforms split.
                d._yMode = b.YMode;
                d._angleDeltaY = b.AngleY;
                if (_search.TxTypes == 1 && maxTx is not (Av1Constants.Tx64x64 or Av1Constants.Tx32x32))
                    TryLuma(b, maxTx, 1, before, ref best);
                int tx = maxTx;
                int depth = _random is null ? _search.TxDepth : _random.Next(3);
                for (int i = 1; i <= Math.Min(depth, Av1Constants.MaxTxDepth[size]) && tx != Av1Constants.Tx4x4; i++)
                {
                    tx = Av1Constants.SplitTxSize[tx];
                    double was = Forced(ref best);
                    TryLuma(b, tx, _search.TxTypes > 0 ? 1 : 0, before, ref best);
                    if (best == was) break;
                }
            }

            d._yMode = Av1Constants.DcPred;
            d._angleDeltaY = 0;
            if (_search.FilterIntra && FilterIntraAllowed(Av1Constants.DcPred, false) && (_random is null || _random.Next(3) == 0))
            {
                double was = Forced(ref best);
                SearchFilterIntra(b, before, ref best);
                best = Math.Min(best, was);
            }
            if (PaletteAllowed() && (_random is null || _random.Next(2) == 0))
            {
                double was = Forced(ref best);
                SearchLumaPalette(b, maxTx, before, ref best);
                best = Math.Min(best, was);
            }

            // Leave the best luma in place: chroma from luma reads it.
            Load(b);
            RestoreLuma(r, c, size);
            int skipCost0 = Cost(SkipCdf(), 0);
            double total = best + _lambdaUnit * skipCost0;
            bool residual = _lumaResidual;
            if (d._hasChroma)
                total += SearchChroma(b, before, ref residual);
            if (!residual)
            {
                b.Skip = true;
                total += _lambdaUnit * (Cost(SkipCdf(), 1) - skipCost0) - _lambdaUnit * _zeroFlagCost;
            }
            return total;
        }

        /// <summary>Under random choices, makes the next candidate win whatever it costs; returns the cost to fall back to if there is none.</summary>
        private double Forced(ref double best)
        {
            double was = best;
            if (_random is not null) best = double.PositiveInfinity;
            return was;
        }

        private static readonly IComparer<Candidate> s_byCost = Comparer<Candidate>.Create((a, b) =>
        {
            int cost = a.Cost.CompareTo(b.Cost);
            return cost != 0 ? cost : (a.Mode * 8 + a.Angle).CompareTo(b.Mode * 8 + b.Angle);
        });

        private Span<ushort> IntraModeCdf()
        {
            var d = _d;
            if (!d._fh.FrameIsIntra)
                return d._cdf.YMode.AsSpan(Av1Constants.SizeGroup[d._miSize] * 14, 14);
            int above = Av1Constants.IntraModeContext[d._availU ? d._st.YModes[(d._miRow - 1) * d._st.MiCols + d._miCol] : Av1Constants.DcPred];
            int left = Av1Constants.IntraModeContext[d._availL ? d._st.YModes[d._miRow * d._st.MiCols + d._miCol - 1] : Av1Constants.DcPred];
            return d._cdf.IntraFrameYMode.AsSpan((above * 5 + left) * 14, 14);
        }

        /// <summary>The bits of the loaded luma mode: mode, angle, filter-intra and palette flags.</summary>
        private int LumaModeCost(ReadOnlySpan<ushort> modeCdf)
        {
            var d = _d;
            int cost = Cost(modeCdf, d._yMode);
            if (d._miSize >= Av1Constants.Block8x8 && IsDirectionalMode(d._yMode))
                cost += Cost(AngleCdf(d._yMode), d._angleDeltaY + 3);
            if (d._yMode == Av1Constants.DcPred && PaletteAllowed())
                cost += Cost(PaletteYFlagCdf(), d._paletteSizeY > 0 ? 1 : 0);
            if (FilterIntraAllowed(d._yMode, d._paletteSizeY > 0))
            {
                cost += Cost(d._cdf.FilterIntra.AsSpan(d._miSize * 3, 3), d._useFilterIntra ? 1 : 0);
                if (d._useFilterIntra)
                    cost += Cost(d._cdf.FilterIntraMode, d._filterIntraMode);
            }
            return cost;
        }

        /// <summary>Predicts the whole block (in transforms of its largest size) and prices the residual by its Hadamard coefficients.</summary>
        private double ScreenLuma(int mode, int angle, ReadOnlySpan<ushort> modeCdf)
        {
            var d = _d;
            d._yMode = mode;
            d._angleDeltaY = angle;
            int tx = Av1Constants.MaxTxSizeRect[d._miSize];
            int x = d._miCol * 4, y = d._miRow * 4, w = Av1Constants.TxWidth[tx], h = Av1Constants.TxHeight[tx];
            PredictIntra(0, x, y, 0, 0, tx);
            _pixels.Residual(0, x, y, w, h, _residual);
            return Av1EncoderPixels.Satd(_residual, w, h) + ScreenLambda * LumaModeCost(modeCdf);
        }

        /// <summary>What a 1/512 bit weighs against a sum of absolute Hadamard coefficients.</summary>
        private double ScreenLambda => (_lossless ? 1 : Math.Sqrt(_lambda)) / 512 * 1.2;

        private bool _lumaResidual;
        /// <summary>The txb_skip bits of a block found to have no residual, which its skip flag saves.</summary>
        private int _zeroFlagCost;
        private int _lumaZeroFlagCost;

        /// <summary>
        /// Codes the luma of the loaded mode with transforms of <paramref name="tx"/>; when it beats <paramref name="best"/>,
        /// records it in <paramref name="b"/> and keeps its pixels and contexts.
        /// </summary>
        private void TryLuma(Av1BlockChoice b, int tx, int typeSearch, byte[] before, ref double best, int extraBits = 0)
        {
            var d = _d;
            MoveContexts(before, b.Row, b.Col, b.Size, 0, 1, save: false);
            d._txSize = tx;
            int size = b.Size;
            int bits = extraBits + LumaModeCost(IntraModeCdf());
            if (!_lossless && size != Av1Constants.Block4x4)
                bits += Cost(TxDepthCdf(), DepthOf(size, tx));
            double cost = _lambdaUnit * bits;
            bool residual = false;
            int zeroFlags = 0;
            int w4 = Av1Constants.TxWidth[tx] >> 2, h4 = Av1Constants.TxHeight[tx] >> 2;
            // The block's own flags start clear; its earlier transform blocks become available as they are coded.
            ForgetBlockFlags(0, size, false);
            int index = 0;
            for (int y = 0; y < Av1Constants.Num4x4BlocksHigh[size]; y += h4)
            {
                for (int x = 0; x < Av1Constants.Num4x4BlocksWide[size]; x += w4, index++)
                {
                    int startX = (b.Col + x) * 4, startY = (b.Row + y) * 4;
                    if (b.Col + x >= d._fh.MiCols || b.Row + y >= d._fh.MiRows) continue;
                    PredictIntra(0, startX, startY, x, y, tx);
                    cost += CodeTrial(0, startX, startY, tx, typeSearch, out int type, out int eob, ref zeroFlags);
                    if (cost >= best) return;
                    residual |= eob > 0;
                    if (index < 16) _trialTypes[index] = (byte)type;
                    MarkDecoded(0, startX >> 2, startY >> 2, w4, h4);
                }
            }
            best = cost;
            b.YMode = d._yMode;
            b.AngleY = d._angleDeltaY;
            b.FilterIntra = d._useFilterIntra;
            b.FilterIntraMode = d._filterIntraMode;
            b.TxSize = tx;
            b.PaletteY = d._paletteSizeY > 0 ? d._curPalY[..d._paletteSizeY] : [];
            b.MapY = d._paletteSizeY > 0 ? (byte[])d._colorMapY.Clone() : null;
            _trialTypes.CopyTo(b.TxTypes, 0);
            _lumaResidual = residual;
            _lumaZeroFlagCost = zeroFlags;
            MoveContexts(_lumaContexts, b.Row, b.Col, size, 0, 1, save: true);
            _pixels.Save(0, b.Col * 4, b.Row * 4, Av1Constants.BlockWidth[size], Av1Constants.BlockHeight[size], _lumaPixels, 0);
        }

        private void RestoreLuma(int r, int c, int size)
        {
            _pixels.Restore(0, c * 4, r * 4, Av1Constants.BlockWidth[size], Av1Constants.BlockHeight[size], _lumaPixels, 0);
            MoveContexts(_lumaContexts, r, c, size, 0, 1, save: false);
            // What the luma transform loop leaves for chroma from luma.
            int w4 = Av1Constants.TxWidth[_d._txSize] >> 2, h4 = Av1Constants.TxHeight[_d._txSize] >> 2;
            if (_lossless) w4 = h4 = 1;
            int cols = Math.Min(Av1Constants.Num4x4BlocksWide[size], _d._fh.MiCols - c), rows = Math.Min(Av1Constants.Num4x4BlocksHigh[size], _d._fh.MiRows - r);
            _d._maxLumaW = (c + (cols + w4 - 1) / w4 * w4) * 4;
            _d._maxLumaH = (r + (rows + h4 - 1) / h4 * h4) * 4;
            _zeroFlagCost = _lumaZeroFlagCost;
        }

        private void ForgetBlockFlags(int plane, int size, bool decoded)
        {
            var d = _d;
            int subX = plane > 0 ? d._seq.SubsamplingX : 0, subY = plane > 0 ? d._seq.SubsamplingY : 0;
            int w = Math.Max(1, Av1Constants.Num4x4BlocksWide[size] >> subX), h = Math.Max(1, Av1Constants.Num4x4BlocksHigh[size] >> subY);
            for (int i = 0; i < h; i++)
                d._blockDecoded[plane].AsSpan((((d._miRow & 15) >> subY) + i + 1) * BdStride + ((d._miCol & 15) >> subX) + 1, w).Fill(decoded);
        }

        /// <summary>
        /// Codes one predicted transform block with the cheapest of the transform types <paramref name="typeSearch"/>
        /// allows, reconstructs it and updates the contexts; returns its cost.
        /// </summary>
        private double CodeTrial(int plane, int startX, int startY, int tx, int typeSearch, out int txType, out int eob, ref int zeroFlags)
        {
            var d = _d;
            int x4 = startX >> 2, y4 = startY >> 2;
            double cost;
            if (_lossless || plane > 0)
            {
                txType = _lossless ? Av1Constants.DctDct : d.ComputeTxType(plane, tx, x4, y4);
                int zero0 = ZeroBlockCost(plane, x4, y4, tx);
                cost = TransformAndQuantize(plane, startX, startY, tx, txType, out eob);
                if (eob == 0) zeroFlags += zero0;
            }
            else
            {
                int zero = ZeroBlockCost(plane, x4, y4, tx);
                int w = Av1Constants.TxWidth[tx], h = Av1Constants.TxHeight[tx];
                _pixels.Residual(plane, startX, startY, w, h, _residual);
                double energy = Energy(_residual, w * h);
                int[] types = TypesOf(d.GetTxSet(tx));
                int own = d._isInter || types.Length == 1 ? Av1Constants.DctDct : Av1Constants.ModeToTxfm[d._yMode];
                if (Array.IndexOf(types, own) < 0) own = Av1Constants.DctDct;
                if (_random is not null) own = types[_random.Next(types.Length)];
                txType = own;
                cost = QuantizeResidual(plane, startX, startY, tx, own, energy, out eob);
                if (_random is null && types.Length > 1 && (eob > 0 || typeSearch > 0))
                {
                    bool swapped = false;
                    foreach (int type in types)
                    {
                        if (type == own || (typeSearch == 0 && (type != Av1Constants.DctDct || eob == 0))) continue;
                        if (!swapped)
                        {
                            Array.Copy(_level, _bestLevel, 1024);
                            swapped = true;
                        }
                        double other = QuantizeResidual(plane, startX, startY, tx, type, energy, out int otherEob);
                        if (other < cost)
                        {
                            (cost, txType, eob) = (other, type, otherEob);
                            Array.Copy(_level, _bestLevel, 1024);
                        }
                    }
                    if (swapped)
                        Array.Copy(_bestLevel, _level, 1024);
                }
                if (eob == 0)
                {
                    txType = Av1Constants.DctDct;
                    zeroFlags += zero;
                }
                d.FillTxTypes(x4, y4, tx, (byte)txType);
            }
            Reconstruct(plane, startX, startY, tx, txType, eob);
            UpdateContexts(plane, x4, y4, tx, eob);
            return cost;
        }

        private void SearchFilterIntra(Av1BlockChoice b, byte[] before, ref double best)
        {
            var d = _d;
            var modeCdf = IntraModeCdf();
            int chosen = 0;
            double screen = double.PositiveInfinity;
            d._useFilterIntra = true;
            for (int m = 0; m < 5; m++)
            {
                d._filterIntraMode = m;
                double cost = _random?.NextDouble() ?? ScreenLuma(Av1Constants.DcPred, 0, modeCdf);
                if (cost < screen)
                    (screen, chosen) = (cost, m);
            }
            if (_random is not null || screen < _candidates[0].Cost * 1.1)
            {
                d._filterIntraMode = chosen;
                TryLuma(b, b.TxSize, _search.TxTypes > 0 ? 1 : 0, before, ref best);
            }
            d._useFilterIntra = false;
            d._filterIntraMode = 0;
        }

        // ----- Chroma -----

        private readonly Candidate[] _uvCandidates = new Candidate[14];
        private readonly ushort[] _chromaPixels = new ushort[64 * 64 * 3];
        private readonly byte[] _chromaContexts = new byte[16 * 4 * 3];

        private double SearchChroma(Av1BlockChoice b, byte[] before, ref bool residual)
        {
            var d = _d;
            var cdf = UvModeCdf(b.YMode);
            int tx = _lossless ? Av1Constants.Tx4x4 : d.GetTxSize(1, b.TxSize);
            d._paletteSizeUv = 0;
            int n = 0;
            for (int mode = 0; mode < Av1Constants.IntraModes; mode++)
            {
                int angle = mode == b.YMode ? b.AngleY : 0;
                if (_random is not null)
                {
                    if (mode != 0 && _random.Next(4) != 0) continue;
                    angle = b.Size >= Av1Constants.Block8x8 && IsDirectionalMode(mode) ? _random.Next(-3, 4) : 0;
                }
                else if (_search.ChromaModes == 1 && mode != b.YMode && mode is not (Av1Constants.DcPred or Av1Constants.SmoothPred or Av1Constants.VPred or Av1Constants.HPred))
                {
                    continue;
                }
                _uvCandidates[n++] = new(mode, angle, _random?.NextDouble() ?? ScreenChroma(mode, angle, cdf, tx));
            }
            Array.Sort(_uvCandidates, 0, n, s_byCost);
            int keep = _random is null ? Math.Min(n, _search.ChromaModes) : 1;

            double best = double.PositiveInfinity;
            bool chromaResidual = false;
            int zeroFlags = 0;
            for (int i = 0; i < keep; i++)
            {
                d._uvMode = _uvCandidates[i].Mode;
                d._angleDeltaUv = _uvCandidates[i].Angle;
                d._cflAlphaU = d._cflAlphaV = 0;
                TryChroma(b, cdf, tx, before, 0, ref best, ref chromaResidual, ref zeroFlags);
            }
            if (_search.Cfl && CflAllowed() && (_random is null || _random.Next(2) == 0))
            {
                d._uvMode = Av1Constants.UvCflPred;
                d._angleDeltaUv = 0;
                (d._cflAlphaU, d._cflAlphaV) = _random is null ? (EstimateCfl(1, tx), EstimateCfl(2, tx)) : (_random.Next(-16, 17), _random.Next(-16, 17));
                if ((d._cflAlphaU | d._cflAlphaV) != 0)
                {
                    if (_random is not null) best = double.PositiveInfinity;
                    TryChroma(b, cdf, tx, before, CflAlphaCost(), ref best, ref chromaResidual, ref zeroFlags);
                }
                d._cflAlphaU = d._cflAlphaV = 0;
            }
            if (PaletteAllowed() && (_random is null || _random.Next(2) == 0))
            {
                double was = Forced(ref best);
                SearchChromaPalette(b, cdf, tx, before, ref best, ref chromaResidual, ref zeroFlags);
                best = Math.Min(best, was);
            }

            MovePixels(_chromaPixels, b.Row, b.Col, b.Size, 1, 3, save: false);
            MoveContexts(_chromaContexts, b.Row, b.Col, b.Size, 1, 3, save: false);
            residual |= chromaResidual;
            _zeroFlagCost += zeroFlags;
            return best;
        }

        private int CflAlphaCost()
        {
            var d = _d;
            int signU = d._cflAlphaU == 0 ? 0 : d._cflAlphaU < 0 ? 1 : 2, signV = d._cflAlphaV == 0 ? 0 : d._cflAlphaV < 0 ? 1 : 2;
            int cost = Cost(d._cdf.CflSign, signU * 3 + signV - 1);
            if (signU != 0)
                cost += Cost(d._cdf.CflAlpha.AsSpan(((signU - 1) * 3 + signV) * 17, 17), Math.Abs(d._cflAlphaU) - 1);
            if (signV != 0)
                cost += Cost(d._cdf.CflAlpha.AsSpan(((signV - 1) * 3 + signU) * 17, 17), Math.Abs(d._cflAlphaV) - 1);
            return cost;
        }

        private int ChromaModeCost(ReadOnlySpan<ushort> cdf)
        {
            var d = _d;
            int cost = Cost(cdf, d._uvMode);
            if (d._miSize >= Av1Constants.Block8x8 && IsDirectionalMode(d._uvMode))
                cost += Cost(AngleCdf(d._uvMode), d._angleDeltaUv + 3);
            if (d._uvMode == Av1Constants.DcPred && PaletteAllowed())
                cost += Cost(PaletteUvFlagCdf(), d._paletteSizeUv > 0 ? 1 : 0);
            return cost;
        }

        private double ScreenChroma(int mode, int angle, ReadOnlySpan<ushort> cdf, int tx)
        {
            var d = _d;
            d._uvMode = mode;
            d._angleDeltaUv = angle;
            int x = (d._miCol >> d._seq.SubsamplingX) * 4, y = (d._miRow >> d._seq.SubsamplingY) * 4;
            int w = Av1Constants.TxWidth[tx], h = Av1Constants.TxHeight[tx];
            double cost = ScreenLambda * ChromaModeCost(cdf);
            for (int plane = 1; plane < 3; plane++)
            {
                PredictIntra(plane, x, y, 0, 0, tx);
                _pixels.Residual(plane, x, y, w, h, _residual);
                cost += Av1EncoderPixels.Satd(_residual, w, h);
            }
            return cost;
        }

        private void TryChroma(Av1BlockChoice b, ReadOnlySpan<ushort> cdf, int tx, byte[] before, int extraBits, ref double best, ref bool residual, ref int zeroFlags)
        {
            var d = _d;
            MoveContexts(before, b.Row, b.Col, b.Size, 1, 3, save: false);
            double cost = _lambdaUnit * (extraBits + ChromaModeCost(cdf));
            bool any = false;
            int zeros = 0;
            int size = d.GetPlaneResidualSize(b.Size, 1);
            int subX = d._seq.SubsamplingX, subY = d._seq.SubsamplingY;
            int w4 = Av1Constants.TxWidth[tx] >> 2, h4 = Av1Constants.TxHeight[tx] >> 2;
            for (int plane = 1; plane < 3; plane++)
            {
                ForgetBlockFlags(plane, b.Size, false);
                for (int y = 0; y < Av1Constants.Num4x4BlocksHigh[size]; y += h4)
                {
                    for (int x = 0; x < Av1Constants.Num4x4BlocksWide[size]; x += w4)
                    {
                        int startX = ((b.Col >> subX) + x) * 4, startY = ((b.Row >> subY) + y) * 4;
                        if (startX >= (d._fh.MiCols * 4) >> subX || startY >= (d._fh.MiRows * 4) >> subY) continue;
                        if (!d._isInter)
                            PredictIntra(plane, startX, startY, x, y, tx);
                        cost += CodeTrial(plane, startX, startY, tx, 0, out _, out int eob, ref zeros);
                        if (cost >= best) return;
                        any |= eob > 0;
                        MarkDecoded(plane, startX >> 2, startY >> 2, w4, h4);
                    }
                }
            }
            best = cost;
            residual = any;
            zeroFlags = zeros;
            b.UvMode = d._uvMode;
            b.AngleUv = d._angleDeltaUv;
            b.CflU = d._cflAlphaU;
            b.CflV = d._cflAlphaV;
            b.PaletteU = d._paletteSizeUv > 0 ? d._curPalU[..d._paletteSizeUv] : [];
            b.PaletteV = d._paletteSizeUv > 0 ? d._curPalV[..d._paletteSizeUv] : [];
            b.MapUv = d._paletteSizeUv > 0 ? (byte[])d._colorMapUv.Clone() : null;
            MovePixels(_chromaPixels, b.Row, b.Col, b.Size, 1, 3, save: true);
            MoveContexts(_chromaContexts, b.Row, b.Col, b.Size, 1, 3, save: true);
        }

        /// <summary>
        /// The chroma-from-luma scale that best fits a plane: the least-squares slope of the DC prediction's residual over
        /// the zero-mean luma, in the units of cfl_alpha.
        /// </summary>
        [SkipLocalsInit]
        private int EstimateCfl(int plane, int tx)
        {
            var d = _d;
            int subX = d._seq.SubsamplingX, subY = d._seq.SubsamplingY;
            int x = (d._miCol >> subX) * 4, y = (d._miRow >> subY) * 4, w = Av1Constants.TxWidth[tx], h = Av1Constants.TxHeight[tx];
            int uvMode = d._uvMode;
            d._uvMode = Av1Constants.DcPred;
            PredictIntra(plane, x, y, 0, 0, tx);
            d._uvMode = uvMode;
            _pixels.Residual(plane, x, y, w, h, _residual);

            Span<int> luma = stackalloc int[32 * 32];
            int shift = 3 - subX - subY, sum = 0;
            int maxX = d._maxLumaW - (1 << subX), maxY = d._maxLumaH - (1 << subY);
            for (int i = 0; i < h; i++)
            {
                int ly = Math.Min((y + i) << subY, maxY);
                for (int j = 0; j < w; j++)
                {
                    int lx = Math.Min((x + j) << subX, maxX);
                    int t = 0;
                    for (int dy = 0; dy <= subY; dy++)
                    {
                        for (int dx = 0; dx <= subX; dx++)
                            t += _pixels.Recon(0, lx + dx, ly + dy);
                    }
                    luma[i * w + j] = t << shift;
                    sum += t << shift;
                }
            }
            int mean = (sum + w * h / 2) / (w * h);
            double cross = 0, power = 0;
            for (int i = 0; i < w * h; i++)
            {
                int a = luma[i] - mean;
                cross += (double)a * _residual[i];
                power += (double)a * a;
            }
            return power == 0 ? 0 : (int)Math.Clamp(Math.Round(64 * cross / power), -16, 16);
        }
    }
}
