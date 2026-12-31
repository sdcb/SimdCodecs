namespace Sdcb.SimdCodecs.Avif.Av1;

internal sealed partial class Av1TileDecoder
{
    internal sealed partial class Encoder
    {
        // Inter blocks: one reference (LAST_FRAME), translation only, the block's transforms split evenly.

        private void LoadNeighbourReferences()
        {
            var d = _d;
            int left = d._miRow * d._st.MiCols + d._miCol - 1, above = (d._miRow - 1) * d._st.MiCols + d._miCol;
            d._leftRef0 = d._availL ? d._st.RefFrames[left * 2] : Av1Constants.IntraFrame;
            d._aboveRef0 = d._availU ? d._st.RefFrames[above * 2] : Av1Constants.IntraFrame;
            d._leftRef1 = d._availL ? d._st.RefFrames[left * 2 + 1] : Av1Constants.NoneFrame;
            d._aboveRef1 = d._availU ? d._st.RefFrames[above * 2 + 1] : Av1Constants.NoneFrame;
            d._leftIntra = d._leftRef0 <= Av1Constants.IntraFrame;
            d._aboveIntra = d._aboveRef0 <= Av1Constants.IntraFrame;
            d._leftSingle = d._leftRef1 <= Av1Constants.IntraFrame;
            d._aboveSingle = d._aboveRef1 <= Av1Constants.IntraFrame;
        }

        private Span<ushort> IsInterCdf()
        {
            var d = _d;
            int ctx = 0;
            if (d._availU && d._availL)
                ctx = d._leftIntra && d._aboveIntra ? 3 : d._leftIntra || d._aboveIntra ? 1 : 0;
            else if (d._availU || d._availL)
                ctx = (d._availU ? d._aboveIntra : d._leftIntra) ? 2 : 0;
            return d._cdf.IsInter.AsSpan(ctx * 3, 3);
        }

        private void CodeInterModeInfo(Av1BlockChoice b)
        {
            _d.FindMvStack(isCompound: false);
            InterMode(b.YMode, b.RefMvIdx, b.MvY, b.MvX, write: true);
            if (_d.NeedsInterpFilter())
                _sym.Symbol(_d.GetInterpFilterCdf(0), b.Filter);
        }

        private int Put(Span<ushort> cdf, int symbol, bool write)
        {
            int cost = Cost(cdf, symbol);
            if (write) _sym.Symbol(cdf, symbol);
            return cost;
        }

        /// <summary>The reference, the mode, the candidate index and the vector difference; returns their bits.</summary>
        private int InterMode(int mode, int refMvIdx, int mvY, int mvX, bool write)
        {
            var d = _d;
            var cdf = d._cdf;
            // LAST_FRAME: single_ref_p1, p3 and p4 all zero.
            int cost = Put(cdf.SingleRef.AsSpan(d.GetSingleRefP1Ctx() * 18, 3), 0, write)
                + Put(cdf.SingleRef.AsSpan((d.GetCompRefCtx() * 6 + 2) * 3, 3), 0, write)
                + Put(cdf.SingleRef.AsSpan((d.GetCompRefP1Ctx() * 6 + 3) * 3, 3), 0, write);

            cost += Put(cdf.NewMv.AsSpan(d._newMvContext * 3, 3), mode == Av1Constants.NewMv ? 0 : 1, write);
            if (mode != Av1Constants.NewMv)
            {
                cost += Put(cdf.ZeroMv.AsSpan(d._zeroMvContext * 3, 3), mode == Av1Constants.GlobalMv ? 0 : 1, write);
                if (mode != Av1Constants.GlobalMv)
                    cost += Put(cdf.RefMv.AsSpan(d._refMvContext * 3, 3), mode == Av1Constants.NearestMv ? 0 : 1, write);
            }
            if (mode is Av1Constants.NewMv or Av1Constants.NearMv)
            {
                for (int i = mode == Av1Constants.NewMv ? 0 : 1, end = i + 2; i < end; i++)
                {
                    if (d._numMvFound <= i + 1) continue;
                    cost += Put(cdf.DrlMode.AsSpan(d._drlCtxStack[i] * 3, 3), refMvIdx == i ? 0 : 1, write);
                    if (refMvIdx == i) break;
                }
            }
            if (mode == Av1Constants.NewMv)
            {
                int at = d._numMvFound <= 1 ? 0 : refMvIdx;
                int dy = mvY - d._refStackMv0Y[at], dx = mvX - d._refStackMv0X[at];
                cost += Put(cdf.MvJoint.AsSpan(0, 5), dy == 0 ? dx == 0 ? Av1Constants.MvJointZero : Av1Constants.MvJointHnzvz
                    : dx == 0 ? Av1Constants.MvJointHzvnz : Av1Constants.MvJointHnzvnz, write);
                if (dy != 0) cost += MvComponent(dy, 0, write);
                if (dx != 0) cost += MvComponent(dx, 1, write);
            }
            return cost;
        }

        /// <summary>The mirror image of ReadMvComponent at quarter-sample precision (differences are even).</summary>
        private int MvComponent(int diff, int comp, bool write)
        {
            var cdf = _d._cdf;
            int cost = Put(cdf.MvSign.AsSpan(comp * 3, 3), diff < 0 ? 1 : 0, write);
            int mag = Math.Abs(diff) - 1;
            int mvClass = mag < 16 ? 0 : Av1Constants.FloorLog2(mag >> 3);
            cost += Put(cdf.MvClass.AsSpan(comp * 12, 12), mvClass, write);
            if (mvClass == 0)
            {
                int bit = mag >> 3;
                return cost + Put(cdf.MvClass0Bit.AsSpan(comp * 3, 3), bit, write)
                    + Put(cdf.MvClass0Fr.AsSpan((comp * 2 + bit) * 5, 5), (mag >> 1) & 3, write);
            }
            int rest = (mag - (Av1Constants.Class0Size << (mvClass + 2))) >> 3;
            for (int i = 0; i < mvClass; i++)
                cost += Put(cdf.MvBit.AsSpan((comp * 10 + i) * 3, 3), (rest >> i) & 1, write);
            return cost + Put(cdf.MvFr.AsSpan(comp * 5, 5), (mag >> 1) & 3, write);
        }

        // ----- Search -----

        private readonly record struct InterCandidate(int Mode, int RefMvIdx, int MvY, int MvX, int Filter, double Cost);

        private readonly List<InterCandidate> _inter = [];
        private readonly ushort[] _interPixels = new ushort[64 * 64 * 3];

        /// <summary>
        /// Looks for an inter coding cheaper than the intra one in place, and leaves the winner's reconstruction and
        /// contexts in place.
        /// </summary>
        private double SearchInter(int r, int c, int size, double intraCost, ref Av1BlockChoice block)
        {
            var d = _d;
            var save = _saves[5];
            MovePixels(save.Pixels, r, c, size, 0, _planes, save: true);
            SaveContexts(save.After, r, c, size);

            bool hasChroma = d._hasChroma;
            d._isInter = true;
            d._refFrame0 = Av1Constants.LastFrame;
            d._refFrame1 = Av1Constants.NoneFrame;
            d._useFilterIntra = false;
            d._paletteSizeY = d._paletteSizeUv = 0;
            d._yMode = Av1Constants.NearestMv;
            d._hasChroma = false; // the screening looks at luma alone
            d.FindMvStack(isCompound: false);
            _inter.Clear();

            Screen(Av1Constants.GlobalMv, 0, d._globalMv0Y, d._globalMv0X, 0);
            if (d._numMvFound > 0 || _random is not null)
                Screen(Av1Constants.NearestMv, 0, d._refStackMv0Y[0], d._refStackMv0X[0], 0);
            for (int i = 1; i < Math.Min(4, d._numMvFound); i++)
                Screen(Av1Constants.NearMv, i, d._refStackMv0Y[i], d._refStackMv0X[i], 0);
            SearchMotion(r, c, size);
            _inter.Sort(static (a, b) => a.Cost != b.Cost ? a.Cost.CompareTo(b.Cost) : (a.Mode * 8 + a.RefMvIdx).CompareTo(b.Mode * 8 + b.RefMvIdx));
            if (_search.MotionRange > 16 || _random is not null)
            {
                var first = _inter[0];
                d._yMode = first.Mode;
                if (d.NeedsInterpFilter())
                {
                    Screen(first.Mode, first.RefMvIdx, first.MvY, first.MvX, Av1Constants.EightTapSmooth);
                    Screen(first.Mode, first.RefMvIdx, first.MvY, first.MvX, Av1Constants.EightTapSharp);
                    _inter.Sort(static (a, b) => a.Cost != b.Cost ? a.Cost.CompareTo(b.Cost) : (a.Mode * 8 + a.Filter).CompareTo(b.Mode * 8 + b.Filter));
                }
            }
            d._hasChroma = hasChroma;

            double best = intraCost;
            if (_random is not null && _random.Next(4) != 0) best = double.PositiveInfinity;
            bool won = false;
            for (int i = 0; i < Math.Min(_search.InterModes, _inter.Count); i++)
            {
                if (i > 0 && _inter[i].Cost > _inter[0].Cost * 1.15) break;
                for (int depth = 0; depth <= Math.Min(_random?.Next(3) ?? (i == 0 ? Math.Min(1, _search.TxDepth) : 0), Av1Constants.MaxTxDepth[size]); depth++)
                {
                    if (TryInter(r, c, size, _inter[i], depth, ref best, ref block))
                        won = true;
                    else if (depth > 0)
                        break;
                }
            }
            if (won)
            {
                MovePixels(_interPixels, r, c, size, 0, _planes, save: false);
                RestoreContexts(_chromaContexts, r, c, size);
            }
            else
            {
                best = intraCost;
                MovePixels(save.Pixels, r, c, size, 0, _planes, save: false);
                RestoreContexts(save.After, r, c, size);
            }
            return best;
        }

        /// <summary>Predicts the luma of a candidate and prices its residual by the Hadamard coefficients.</summary>
        private double Screen(int mode, int refMvIdx, int mvY, int mvX, int filter)
        {
            var d = _d;
            if (_inter.Exists(c => c.Mode != Av1Constants.NewMv && mode != Av1Constants.NewMv && c.MvY == mvY && c.MvX == mvX && c.Filter == filter && c.Mode == mode))
                return double.PositiveInfinity;
            double cost = PriceMotion(mvY, mvX, filter);
            d._yMode = mode;
            d._refMvIdx = refMvIdx;
            int bits = InterMode(mode, refMvIdx, mvY, mvX, write: false);
            if (d.NeedsInterpFilter())
                bits += Cost(d.GetInterpFilterCdf(0), filter);
            cost = _random?.NextDouble() ?? cost + ScreenLambda * bits;
            _inter.Add(new(mode, refMvIdx, mvY, mvX, filter, cost));
            return cost;
        }

        private double PriceMotion(int mvY, int mvX, int filter)
        {
            var d = _d;
            // The luma predictor reads the vector and filter of the block's first cell.
            int cell = d._miRow * d._st.MiCols + d._miCol;
            d._st.RefFrames[cell * 2] = Av1Constants.LastFrame;
            d._st.RefFrames[cell * 2 + 1] = Av1Constants.NoneFrame;
            d._st.Mvs[cell * 4] = (short)mvY;
            d._st.Mvs[cell * 4 + 1] = (short)mvX;
            d._st.InterpFilters[cell * 2] = d._st.InterpFilters[cell * 2 + 1] = (byte)filter;
            d._mv0Y = mvY;
            d._mv0X = mvX;
            d._interpFilterV = d._interpFilterH = filter;
            d.ComputePrediction();
            int w = Av1Constants.BlockWidth[d._miSize], h = Av1Constants.BlockHeight[d._miSize];
            _pixels.Residual(0, d._miCol * 4, d._miRow * 4, w, h, _residual);
            return Av1EncoderPixels.Satd(_residual, w, h);
        }

        /// <summary>
        /// Finds a new vector: a shrinking-step search over whole samples from the predicted vectors, then half- and
        /// quarter-sample steps with the real interpolation.
        /// </summary>
        private void SearchMotion(int r, int c, int size)
        {
            var d = _d;
            var reference = d._session.RefFrames[0].Picture!;
            int x = c * 4, y = r * 4, w = Av1Constants.BlockWidth[size], h = Av1Constants.BlockHeight[size];
            int bestY = 0, bestX = 0;
            long bestSad = long.MaxValue;
            double weight = (_lossless ? 1 : Math.Sqrt(_lambda)) * 2;

            void Consider(int my, int mx)
            {
                if (Math.Abs(my) > 1000 || Math.Abs(mx) > 1000) return;
                long sad = _pixels.Sad(reference, x, y, w, h, my, mx);
                if (sad == long.MaxValue) return;
                // Longer vectors cost more bits: about two per doubling and axis.
                sad += (long)(weight * (Av1Constants.FloorLog2(Math.Abs(my) + 1) + Av1Constants.FloorLog2(Math.Abs(mx) + 1)));
                if (sad < bestSad) (bestSad, bestY, bestX) = (sad, my, mx);
            }

            Consider(0, 0);
            for (int i = 0; i < Math.Min(3, d._numMvFound); i++)
                Consider(d._refStackMv0Y[i] >> 3, d._refStackMv0X[i] >> 3);
            for (int step = _search.MotionRange / 2; step >= 1; step >>= 1)
            {
                for (int round = 0; round < 4; round++)
                {
                    int cy = bestY, cx = bestX;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if ((dy | dx) != 0) Consider(cy + dy * step, cx + dx * step);
                        }
                    }
                    if (cy == bestY && cx == bestX) break;
                }
            }
            if (bestSad == long.MaxValue) return;

            int mvY = bestY * 8, mvX = bestX * 8;
            if (_random is not null)
            {
                mvY += _random.Next(-3, 4) * 2;
                mvX += _random.Next(-3, 4) * 2;
            }
            else if (!d._fh.ForceIntegerMv)
            {
                double best = PriceMotion(mvY, mvX, 0);
                foreach (int step in (ReadOnlySpan<int>)[4, 2])
                {
                    int cy = mvY, cx = mvX;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if ((dy | dx) == 0) continue;
                            double cost = PriceMotion(cy + dy * step, cx + dx * step, 0);
                            if (cost < best) (best, mvY, mvX) = (cost, cy + dy * step, cx + dx * step);
                        }
                    }
                }
            }
            // The cheapest predictor to code it against.
            int index = 0, least = int.MaxValue;
            for (int i = 0; i < Math.Clamp(d._numMvFound, 1, 3); i++)
            {
                int bits = InterMode(Av1Constants.NewMv, i, mvY, mvX, write: false);
                if (bits < least) (least, index) = (bits, i);
            }
            if (_random is not null) index = _random.Next(Math.Clamp(d._numMvFound, 1, 3));
            Screen(Av1Constants.NewMv, index, mvY, mvX, 0);
        }

        /// <summary>Codes an inter candidate in full, with and without its residual; keeps it when it beats <paramref name="best"/>.</summary>
        private bool TryInter(int r, int c, int size, in InterCandidate candidate, int depth, ref double best, ref Av1BlockChoice block)
        {
            var d = _d;
            int maxTx = _lossless ? Av1Constants.Tx4x4 : Av1Constants.MaxTxSizeRect[size], tx = maxTx;
            for (int i = 0; i < depth && !_lossless; i++)
                tx = Av1Constants.SplitTxSize[tx];
            var b = new Av1BlockChoice
            {
                Row = r, Col = c, Size = size, IsInter = true, YMode = candidate.Mode, RefMvIdx = candidate.RefMvIdx,
                MvY = candidate.MvY, MvX = candidate.MvX, Filter = candidate.Filter, TxSize = tx,
            };
            Load(b);
            StoreModeInfo();
            d.ComputePrediction();
            int bits = InterMode(b.YMode, b.RefMvIdx, b.MvY, b.MvX, write: false) + Cost(IsInterCdf(), 1);
            if (d.NeedsInterpFilter())
                bits += Cost(d.GetInterpFilterCdf(0), b.Filter);
            double common = _lambdaUnit * bits;

            // No residual: the prediction's own error.
            double skipCost = common + _lambdaUnit * Cost(SkipCdf(), 1);
            long error = 0;
            int planes = d._hasChroma ? 3 : 1;
            for (int p = 0; p < planes; p++)
            {
                PlaneRectangle(p, r, c, size, out int px, out int py, out int pw, out int ph);
                error += _pixels.Sse(p, px, py, pw, ph);
            }
            bool skipAllowed = !_lossless || error == 0;
            skipCost += _lossless ? 0 : error;
            bool won = false;
            if (skipAllowed && (skipCost < best || _random is not null && _random.Next(4) == 0) && depth == 0)
            {
                best = skipCost;
                b.Skip = true;
                b.TxSize = _lossless ? Av1Constants.Tx4x4 : maxTx;
                block = b;
                won = true;
                MovePixels(_interPixels, r, c, size, 0, _planes, save: true);
                RestoreContexts(_saves[5].Before, r, c, size);
                d.ResetBlockContext(Av1Constants.Num4x4BlocksWide[size], Av1Constants.Num4x4BlocksHigh[size]);
                SaveContexts(_chromaContexts, r, c, size);
                if (error == 0) return true;
                b = new Av1BlockChoice
                {
                    Row = r, Col = c, Size = size, IsInter = true, YMode = candidate.Mode, RefMvIdx = candidate.RefMvIdx,
                    MvY = candidate.MvY, MvX = candidate.MvX, Filter = candidate.Filter, TxSize = tx,
                };
            }

            RestoreContexts(_saves[5].Before, r, c, size);
            double cost = common + _lambdaUnit * (Cost(SkipCdf(), 0) + (_lossless || size == Av1Constants.Block4x4 ? 0 : VarTxCost(r, c, maxTx, 0, depth)));
            bool residual = false;
            int index = 0, zeroFlags = 0;
            if (_lossless)
            {
                for (int y = 0; y < Av1Constants.Num4x4BlocksHigh[size]; y++)
                {
                    for (int x = 0; x < Av1Constants.Num4x4BlocksWide[size]; x++)
                        CostTree(b, r + y, c + x, tx, ref index, ref cost, ref residual, ref zeroFlags);
                }
            }
            else
            {
                CostTree(b, r, c, maxTx, ref index, ref cost, ref residual, ref zeroFlags);
            }
            if (planes > 1 && cost < best)
            {
                int uvTx = _lossless ? Av1Constants.Tx4x4 : d.GetTxSize(1, tx);
                int uvSize = d.GetPlaneResidualSize(size, 1);
                int subX = d._seq.SubsamplingX, subY = d._seq.SubsamplingY;
                for (int p = 1; p < 3; p++)
                {
                    for (int y = 0; y < Av1Constants.Num4x4BlocksHigh[uvSize]; y += Av1Constants.TxHeight[uvTx] >> 2)
                    {
                        for (int x = 0; x < Av1Constants.Num4x4BlocksWide[uvSize]; x += Av1Constants.TxWidth[uvTx] >> 2)
                        {
                            int startX = ((c >> subX) + x) * 4, startY = ((r >> subY) + y) * 4;
                            if (startX >= (d._fh.MiCols * 4) >> subX || startY >= (d._fh.MiRows * 4) >> subY) continue;
                            cost += CodeTrial(p, startX, startY, uvTx, 0, out _, out int eob, ref zeroFlags);
                            residual |= eob > 0;
                        }
                    }
                }
            }
            if (cost >= best || !residual) return won;
            best = cost;
            block = b;
            MovePixels(_interPixels, r, c, size, 0, _planes, save: true);
            SaveContexts(_chromaContexts, r, c, size);
            return true;
        }

        private int VarTxCost(int row, int col, int txSz, int depth, int target)
        {
            // Costs every flag in the first one's context; the flags' own context changes little.
            if (txSz == Av1Constants.Tx4x4 || depth == Av1Constants.MaxVarTxDepth) return 0;
            int cost = Cost(TxfmSplitCdf(row, col, txSz), depth < target ? 1 : 0);
            if (depth >= target) return cost;
            int sub = Av1Constants.SplitTxSize[txSz];
            int parts = Av1Constants.TxWidth[txSz] * Av1Constants.TxHeight[txSz] / (Av1Constants.TxWidth[sub] * Av1Constants.TxHeight[sub]);
            return cost + parts * VarTxCost(row, col, sub, depth + 1, target);
        }

        private void CostTree(Av1BlockChoice b, int row, int col, int txSz, ref int index, ref double cost, ref bool residual, ref int zeroFlags)
        {
            if (row >= _d._fh.MiRows || col >= _d._fh.MiCols) return;
            if (txSz == b.TxSize)
            {
                cost += CodeTrial(0, col * 4, row * 4, txSz, _search.TxTypes == 2 ? 1 : 0, out int type, out int eob, ref zeroFlags);
                if (index < 16) b.TxTypes[index] = (byte)type;
                index++;
                residual |= eob > 0;
                return;
            }
            int sub = Av1Constants.SplitTxSize[txSz];
            for (int i = 0; i < Av1Constants.TxHeight[txSz] >> 2; i += Av1Constants.TxHeight[sub] >> 2)
            {
                for (int j = 0; j < Av1Constants.TxWidth[txSz] >> 2; j += Av1Constants.TxWidth[sub] >> 2)
                    CostTree(b, row + i, col + j, sub, ref index, ref cost, ref residual, ref zeroFlags);
            }
        }
    }
}
