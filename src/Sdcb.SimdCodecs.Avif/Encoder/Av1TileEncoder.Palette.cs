namespace Sdcb.SimdCodecs.Avif.Av1;

internal sealed partial class Av1TileDecoder
{
    internal sealed partial class Encoder
    {
        // Palette syntax (§5.11.46, §5.11.49, §5.11.50) and search. The writers double as cost functions: with write false
        // they only add up what they would write.

        private Span<ushort> PaletteYFlagCdf()
        {
            var d = _d;
            int ctx = 0;
            if (d._availU && d._paletteSizesY![(d._miRow - 1) * d._st.MiCols + d._miCol] > 0) ctx++;
            if (d._availL && d._paletteSizesY![d._miRow * d._st.MiCols + d._miCol - 1] > 0) ctx++;
            return d._cdf.PaletteYMode.AsSpan((PaletteSizeContext * 3 + ctx) * 3, 3);
        }

        private Span<ushort> PaletteUvFlagCdf() => _d._cdf.PaletteUvMode.AsSpan((_d._paletteSizeY > 0 ? 1 : 0) * 3, 3);

        private int PaletteSizeContext => Av1Constants.MiWidthLog2[_d._miSize] + Av1Constants.MiHeightLog2[_d._miSize] - 2;

        private void CodePaletteModeInfo(Av1BlockChoice b)
        {
            if (b.YMode == Av1Constants.DcPred)
            {
                _sym.Symbol(PaletteYFlagCdf(), b.PaletteY.Length > 0 ? 1 : 0);
                if (b.PaletteY.Length > 0)
                    PaletteColors(b.PaletteY, chroma: false, write: true);
            }
            if (_d._hasChroma && b.UvMode == Av1Constants.DcPred)
            {
                _sym.Symbol(PaletteUvFlagCdf(), b.PaletteU.Length > 0 ? 1 : 0);
                if (b.PaletteU.Length > 0)
                {
                    PaletteColors(b.PaletteU, chroma: true, write: true);
                    _sym.Bool(0); // delta_encode_palette_colors_v
                    foreach (int v in b.PaletteV)
                        _sym.Literal(v, _d._seq.BitDepth);
                }
            }
        }

        /// <summary>palette_size and the ascending colours: those in the neighbours' cache by a flag each, the rest as deltas.</summary>
        private int PaletteColors(ReadOnlySpan<int> colors, bool chroma, bool write)
        {
            var d = _d;
            int bitDepth = d._seq.BitDepth, n = colors.Length;
            var sizeCdf = (chroma ? d._cdf.PaletteUvSize : d._cdf.PaletteYSize).AsSpan(PaletteSizeContext * 8, 8);
            int cost = Cost(sizeCdf, n - 2);
            if (write) _sym.Symbol(sizeCdf, n - 2);

            Span<int> fresh = stackalloc int[8];
            Span<bool> cached = stackalloc bool[8];
            cached.Clear();
            int cacheN = d.GetPaletteCache(chroma), found = 0;
            for (int i = 0; i < cacheN && found < n; i++)
            {
                int hit = -1;
                for (int k = 0; k < n && hit < 0; k++)
                {
                    if (!cached[k] && colors[k] == d._palCache[i]) hit = k;
                }
                if (hit >= 0)
                {
                    cached[hit] = true;
                    found++;
                }
                cost += BitCost;
                if (write) _sym.Bool(hit >= 0 ? 1 : 0);
            }
            int m = 0;
            for (int k = 0; k < n; k++)
            {
                if (!cached[k]) fresh[m++] = colors[k];
            }
            if (m == 0) return cost;

            cost += bitDepth * BitCost;
            if (write) _sym.Literal(fresh[0], bitDepth);
            if (m == 1) return cost;
            int least = chroma ? 0 : 1, widest = 0;
            for (int k = 1; k < m; k++)
                widest = Math.Max(widest, fresh[k] - fresh[k - 1] - least);
            int extra = Math.Clamp(Av1Constants.CeilLog2(widest + 1) - (bitDepth - 3), 0, 3);
            int bits = bitDepth - 3 + extra;
            cost += 2 * BitCost;
            if (write) _sym.Literal(extra, 2);
            for (int k = 1; k < m; k++)
            {
                cost += bits * BitCost;
                if (write) _sym.Literal(fresh[k] - fresh[k - 1] - least, bits);
                bits = Math.Min(bits, Av1Constants.CeilLog2((1 << bitDepth) - fresh[k] - least));
            }
            return cost;
        }

        private void PaletteMapSize(bool chroma, out int onW, out int onH, out int w, out int h)
        {
            var d = _d;
            int subX = chroma ? d._seq.SubsamplingX : 0, subY = chroma ? d._seq.SubsamplingY : 0;
            w = Av1Constants.BlockWidth[d._miSize] >> subX;
            h = Av1Constants.BlockHeight[d._miSize] >> subY;
            onW = Math.Min(Av1Constants.BlockWidth[d._miSize], (d._fh.MiCols - d._miCol) * 4) >> subX;
            onH = Math.Min(Av1Constants.BlockHeight[d._miSize], (d._fh.MiRows - d._miRow) * 4) >> subY;
        }

        private void CodePaletteMap(byte[] map, int n, bool chroma) => PaletteMap(map, n, chroma, write: true);

        /// <summary>The mirror image of DecodePaletteMap: each colour index by its rank among the neighbours' colours.</summary>
        private int PaletteMap(byte[] map, int n, bool chroma, bool write)
        {
            PaletteMapSize(chroma, out int onW, out int onH, out _, out _);
            ushort[] table = chroma ? _d._cdf.PaletteUvColor[n - 2] : _d._cdf.PaletteYColor[n - 2];

            // color_index_map[0][0] as ns(n)
            int w = Av1Constants.FloorLog2(n) + 1, m = (1 << w) - n, first = map[0];
            int cost = (first < m ? w - 1 : w) * BitCost;
            if (write)
            {
                if (first < m) _sym.Literal(first, w - 1);
                else _sym.Literal(first + m, w);
            }

            Span<int> order = stackalloc int[8];
            Span<int> scores = stackalloc int[8];
            for (int i = 1; i < onH + onW - 1; i++)
            {
                for (int c = Math.Min(i, onW - 1), stop = Math.Max(0, i - onH + 1); c >= stop; c--)
                {
                    int r = i - c, scored = 0;
                    if (c > 0) AddScore(ref scored, order, scores, map[r * 64 + c - 1], 2);
                    if (r > 0 && c > 0) AddScore(ref scored, order, scores, map[(r - 1) * 64 + c - 1], 1);
                    if (r > 0) AddScore(ref scored, order, scores, map[(r - 1) * 64 + c], 2);
                    for (int p = 1; p < scored; p++)
                    {
                        for (int q = p; q > 0 && (scores[q] > scores[q - 1] || (scores[q] == scores[q - 1] && order[q] < order[q - 1])); q--)
                        {
                            (scores[q], scores[q - 1]) = (scores[q - 1], scores[q]);
                            (order[q], order[q - 1]) = (order[q - 1], order[q]);
                        }
                    }
                    int hash = 0;
                    for (int k = 0; k < scored; k++)
                        hash += scores[k] * Av1Tables.PaletteColorHashMultipliers[k];

                    int color = map[r * 64 + c];
                    int index = order[..scored].IndexOf(color);
                    if (index < 0)
                    {
                        index = scored + color;
                        for (int k = 0; k < scored; k++)
                        {
                            if (order[k] < color) index--;
                        }
                    }
                    var cdf = table.AsSpan(Av1Tables.PaletteColorContext[hash] * (n + 1), n + 1);
                    cost += Cost(cdf, index);
                    if (write) _sym.Symbol(cdf, index);
                }
            }
            return cost;
        }

        private readonly int[] _sampleU = new int[4096], _sampleV = new int[4096];

        private void SearchLumaPalette(Av1BlockChoice b, int maxTx, byte[] before, ref double best)
        {
            var d = _d;
            PaletteMapSize(false, out int onW, out int onH, out int w, out int h);
            for (int y = 0; y < onH; y++)
            {
                for (int x = 0; x < onW; x++)
                    _sampleU[y * onW + x] = _pixels.Source(0, b.Col * 4 + x, b.Row * 4 + y);
            }
            int n = ChoosePalette(onW * onH, pairs: false, d._curPalY, null);
            if (n < 2) return;
            MapPalette(d._colorMapY, onW, onH, w, h, n, d._curPalY, null);
            d._paletteSizeY = n;
            int bits = PaletteColors(d._curPalY.AsSpan(0, n), chroma: false, write: false) + PaletteMap(d._colorMapY, n, chroma: false, write: false);
            TryLuma(b, maxTx, _search.TxTypes > 0 ? 1 : 0, before, ref best, bits);
            d._paletteSizeY = 0;
        }

        private void SearchChromaPalette(Av1BlockChoice b, ReadOnlySpan<ushort> cdf, int tx, byte[] before, ref double best, ref bool residual, ref int zeroFlags)
        {
            var d = _d;
            PaletteMapSize(true, out int onW, out int onH, out int w, out int h);
            int x0 = (b.Col >> d._seq.SubsamplingX) * 4, y0 = (b.Row >> d._seq.SubsamplingY) * 4;
            for (int y = 0; y < onH; y++)
            {
                for (int x = 0; x < onW; x++)
                {
                    _sampleU[y * onW + x] = _pixels.Source(1, x0 + x, y0 + y);
                    _sampleV[y * onW + x] = _pixels.Source(2, x0 + x, y0 + y);
                }
            }
            int n = ChoosePalette(onW * onH, pairs: true, d._curPalU, d._curPalV);
            if (n < 2) return;
            MapPalette(d._colorMapUv, onW, onH, w, h, n, d._curPalU, d._curPalV);
            d._uvMode = Av1Constants.DcPred;
            d._angleDeltaUv = 0;
            d._paletteSizeUv = n;
            int bits = PaletteColors(d._curPalU.AsSpan(0, n), chroma: true, write: false) + (1 + n * d._seq.BitDepth) * BitCost
                + PaletteMap(d._colorMapUv, n, chroma: true, write: false);
            TryChroma(b, cdf, tx, before, bits, ref best, ref residual, ref zeroFlags);
            d._paletteSizeUv = 0;
        }

        /// <summary>
        /// Picks at most eight colours (or colour pairs) for the first <paramref name="count"/> samples, ascending: all of
        /// them when they are that few, cluster centres when they are not many more, none (0) otherwise.
        /// </summary>
        private int ChoosePalette(int count, bool pairs, int[] first, int[]? second)
        {
            const int limit = 64;
            Span<long> keys = stackalloc long[limit];
            Span<int> counts = stackalloc int[limit];
            int distinct = 0;
            for (int i = 0; i < count; i++)
            {
                long key = pairs ? (long)_sampleU[i] << 16 | (uint)_sampleV[i] : _sampleU[i];
                int at = keys[..distinct].IndexOf(key);
                if (at < 0)
                {
                    if (distinct == limit) return 0;
                    at = distinct++;
                    keys[at] = key;
                    counts[at] = 0;
                }
                counts[at]++;
            }
            if (distinct < 2) return 0;
            keys[..distinct].Sort(counts[..distinct]);
            Span<long> chosen = stackalloc long[8];
            int n = distinct;
            if (n <= 8)
            {
                keys[..n].CopyTo(chosen);
            }
            else
            {
                n = 8;
                Cluster(keys[..distinct], counts[..distinct], pairs, chosen);
                chosen.Sort();
                int unique = 1;
                for (int i = 1; i < n; i++)
                {
                    if (chosen[i] != chosen[unique - 1]) chosen[unique++] = chosen[i];
                }
                n = unique;
                if (n < 2) return 0;
            }
            for (int i = 0; i < n; i++)
            {
                first[i] = pairs ? (int)(chosen[i] >> 16) : (int)chosen[i];
                if (second is not null) second[i] = (int)(chosen[i] & 0xFFFF);
            }
            return n;
        }

        /// <summary>A few rounds of k-means over the distinct colours, started from evenly spaced ones.</summary>
        private static void Cluster(ReadOnlySpan<long> keys, ReadOnlySpan<int> counts, bool pairs, Span<long> centres)
        {
            int k = centres.Length;
            for (int i = 0; i < k; i++)
                centres[i] = keys[(2 * i + 1) * keys.Length / (2 * k)];
            Span<long> sumA = stackalloc long[8], sumB = stackalloc long[8], weight = stackalloc long[8];
            for (int round = 0; round < 8; round++)
            {
                sumA.Clear();
                sumB.Clear();
                weight.Clear();
                for (int i = 0; i < keys.Length; i++)
                {
                    int at = Nearest(keys[i], centres, pairs);
                    sumA[at] += (pairs ? keys[i] >> 16 : keys[i]) * counts[i];
                    sumB[at] += (pairs ? keys[i] & 0xFFFF : 0) * counts[i];
                    weight[at] += counts[i];
                }
                for (int i = 0; i < k; i++)
                {
                    if (weight[i] == 0) continue;
                    long a = (sumA[i] + weight[i] / 2) / weight[i], c = (sumB[i] + weight[i] / 2) / weight[i];
                    centres[i] = pairs ? a << 16 | c : a;
                }
            }
        }

        private static int Nearest(long key, ReadOnlySpan<long> centres, bool pairs)
        {
            int best = 0;
            long least = long.MaxValue;
            for (int i = 0; i < centres.Length; i++)
            {
                long a = pairs ? (key >> 16) - (centres[i] >> 16) : key - centres[i];
                long b = pairs ? (key & 0xFFFF) - (centres[i] & 0xFFFF) : 0;
                long distance = a * a + b * b;
                if (distance < least) (least, best) = (distance, i);
            }
            return best;
        }

        /// <summary>Maps the samples to their nearest colours, extended past the frame's edge as the decoder extends the map.</summary>
        private void MapPalette(byte[] map, int onW, int onH, int w, int h, int n, int[] first, int[]? second)
        {
            Span<long> centres = stackalloc long[n];
            for (int i = 0; i < n; i++)
                centres[i] = second is null ? first[i] : (long)first[i] << 16 | (uint)second[i];
            for (int y = 0; y < onH; y++)
            {
                for (int x = 0; x < onW; x++)
                {
                    int i = y * onW + x;
                    map[y * 64 + x] = (byte)Nearest(second is null ? _sampleU[i] : (long)_sampleU[i] << 16 | (uint)_sampleV[i], centres, second is not null);
                }
                map.AsSpan(y * 64 + onW, w - onW).Fill(map[y * 64 + onW - 1]);
            }
            for (int y = onH; y < h; y++)
                map.AsSpan((onH - 1) * 64, w).CopyTo(map.AsSpan(y * 64));
        }
    }
}
