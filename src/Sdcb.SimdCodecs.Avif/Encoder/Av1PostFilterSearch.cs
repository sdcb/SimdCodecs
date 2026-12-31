namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// Chooses the frame's deblocking levels and CDEF strengths by the squared error they leave, running the decoder's own
/// filters on the reconstruction.
/// </summary>
internal static class Av1PostFilterSearch
{
    internal static Av1FrameConfig Choose(Av1SequenceConfig config, Av1FrameConfig frame, Av1SequenceHeader seq,
        Func<byte[], Av1FrameHeader> parse, Av1Picture source, Av1Picture recon, Av1FrameState state,
        Av1TileDecoder.Encoder[] tiles, Av1EncoderSettings settings)
    {
        if (settings.RandomSeed is int seed)
        {
            var random = new Random(seed);
            frame = frame with
            {
                LoopFilter = [random.Next(64), random.Next(64), random.Next(64), random.Next(64)],
                CdefDamping = random.Next(3, 7),
                CdefY = [.. Enumerable.Range(0, 8).Select(_ => random.Next(64))],
                CdefUv = [.. Enumerable.Range(0, 8).Select(_ => random.Next(64))],
            };
            foreach (var tile in tiles)
            {
                foreach (var (row, col, at) in tile.CdefLiterals)
                {
                    int idx = random.Next(8);
                    state.CdefIdx[row * state.CdefCols + col] = (sbyte)idx;
                    tile.Symbols.Patch(at, idx, 3);
                }
            }
            return frame;
        }

        Av1FrameHeader Header(Av1FrameConfig f) => parse(Av1HeaderWriter.Frame(config, f));

        // Deblocking: descend from the level the quantizer suggests, luma first, then each chroma plane.
        var scratch = recon.Clone();
        double step = Av1Transform.GetAcQuant(Header(frame), seq.BitDepth, 0, 0, frame.BaseQIdx) / (8.0 * (1 << (seq.BitDepth - 8)));
        int guess = Math.Clamp((int)Math.Round(step * 0.45), 0, 63);
        int luma = SearchLevel(guess, settings.Effort, level => Deblocked(frame with { LoopFilter = [level, level, 0, 0] }, 0));
        int[] levels = [luma, luma, 0, 0];
        if (seq.NumPlanes > 1 && luma > 0)
        {
            for (int p = 1; p < 3; p++)
            {
                int plane = p;
                levels[p + 1] = SearchLevel(luma, settings.Effort, level =>
                {
                    int[] trial = [luma, luma, 0, 0];
                    trial[plane + 1] = level;
                    return Deblocked(frame with { LoopFilter = trial }, plane);
                });
            }
        }
        frame = frame with { LoopFilter = levels };

        long Deblocked(Av1FrameConfig f, int plane)
        {
            for (int p = 0; p < recon.PlaneCount; p++)
            {
                if (p == plane)
                    Array.Copy(recon.RawPlanes[p], scratch.RawPlanes[p], recon.PlaneLengths[p]);
            }
            Av1LoopFilter.Apply(seq, Header(f), scratch, state);
            return PlaneError(source, scratch, plane);
        }

        return ChooseCdef(frame, Header, seq, source, recon, scratch, state, tiles, settings, step);
    }

    /// <summary>The level with the least error near <paramref name="start"/>: a descent with halving steps.</summary>
    private static int SearchLevel(int start, int effort, Func<int, long> error)
    {
        if (effort <= 1) return start;
        var known = new Dictionary<int, long>();
        long Error(int level) => known.TryGetValue(level, out long e) ? e : known[level] = error(level);
        int best = start;
        for (int step = Math.Max(1, start / 3); step >= 1; step /= 2)
        {
            int centre = best;
            foreach (int level in (int[])[Math.Max(0, centre - step), Math.Min(63, centre + step)])
            {
                if (Error(level) < Error(best)) best = level;
            }
            if (effort < 5 && step <= 2) break;
        }
        return best;
    }

    private static long PlaneError(Av1Picture a, Av1Picture b, int plane)
    {
        var pixels = Av1EncoderPixels.Create(a, b);
        int w = a.OutputPlaneWidth(plane), h = a.OutputPlaneHeight(plane);
        long sum = 0;
        for (int y = 0; y < h; y += 64)
        {
            for (int x = 0; x < w; x += 64)
                sum += pixels.Sse(plane, x, y, Math.Min(64, w - x), Math.Min(64, h - y));
        }
        return sum;
    }

    // Strengths worth trying, as primary << 2 | secondary code; the first is off.
    private static readonly int[] s_few = [0, 1 << 2 | 1, 3 << 2 | 1, 6 << 2 | 2];
    private static readonly int[] s_many = [0, 0 << 2 | 1, 1 << 2, 1 << 2 | 1, 2 << 2 | 1, 3 << 2, 3 << 2 | 1, 4 << 2 | 1, 5 << 2 | 2, 7 << 2 | 1, 7 << 2 | 2, 10 << 2 | 2, 14 << 2 | 3];

    /// <summary>
    /// Filters the deblocked frame with each candidate strength (the same for luma and chroma), measures every 64x64 block
    /// under each, and keeps the few pairs of strengths that together leave the least error.
    /// </summary>
    private static Av1FrameConfig ChooseCdef(Av1FrameConfig frame, Func<Av1FrameConfig, Av1FrameHeader> header, Av1SequenceHeader seq,
        Av1Picture source, Av1Picture recon, Av1Picture scratch, Av1FrameState state, Av1TileDecoder.Encoder[] tiles,
        Av1EncoderSettings settings, double step)
    {
        int[] strengths = settings.Effort <= 1 ? [0] : settings.Effort < 6 ? s_few : s_many;
        int damping = Math.Clamp(3 + (int)Math.Log2(Math.Max(1, step / 12)), 3, 6);
        frame = frame with { CdefDamping = damping };
        int planes = seq.NumPlanes, blocks = state.CdefRows * state.CdefCols;
        var error = new long[strengths.Length, 2, blocks];

        for (int p = 0; p < planes; p++)
            Array.Copy(recon.RawPlanes[p], scratch.RawPlanes[p], recon.PlaneLengths[p]);
        Av1LoopFilter.Apply(seq, header(frame), scratch, state);
        var filtered = recon.Clone();
        for (int s = 0; s < strengths.Length; s++)
        {
            // Every coded block's index is still zero, so strength 0 applies to the whole frame.
            var fh = header(frame with { CdefY = Repeat(strengths[s]), CdefUv = Repeat(strengths[s]) });
            Av1Cdef.Apply(seq, fh, scratch, state, scratch.RawPlanes, filtered.RawPlanes);
            var pixels = Av1EncoderPixels.Create(source, filtered);
            for (int b = 0; b < blocks; b++)
            {
                for (int p = 0; p < planes; p++)
                {
                    int subX = p > 0 ? seq.SubsamplingX : 0, subY = p > 0 ? seq.SubsamplingY : 0;
                    int x = b % state.CdefCols * 64 >> subX, y = b / state.CdefCols * 64 >> subY;
                    int w = Math.Min(64 >> subX, source.OutputPlaneWidth(p) - x), h = Math.Min(64 >> subY, source.OutputPlaneHeight(p) - y);
                    if (w > 0 && h > 0)
                        error[s, p > 0 ? 1 : 0, b] += pixels.Sse(p, x, y, w, h);
                }
            }
        }

        // Greedily add the pair of strengths that lowers the total most, up to the count whose index bits pay.
        var chosen = new List<(int Y, int Uv)>();
        var current = new long[blocks];
        Array.Fill(current, long.MaxValue / 4);
        double lambda = 0.13 * Math.Pow(step * (1 << (seq.BitDepth - 8)), 2);
        double bestTotal = double.PositiveInfinity;
        int bestCount = 1;
        for (int n = 0; n < Math.Min(8, strengths.Length * strengths.Length); n++)
        {
            long least = long.MaxValue;
            (int Y, int Uv) add = default;
            for (int y = 0; y < strengths.Length; y++)
            {
                for (int uv = 0; uv < (planes > 1 ? strengths.Length : 1); uv++)
                {
                    long sum = 0;
                    for (int b = 0; b < blocks; b++)
                        sum += Math.Min(current[b], error[y, 0, b] + error[uv, 1, b]);
                    if (sum < least) (least, add) = (sum, (y, uv));
                }
            }
            chosen.Add(add);
            for (int b = 0; b < blocks; b++)
                current[b] = Math.Min(current[b], error[add.Y, 0, b] + error[add.Uv, 1, b]);
            if (n + 1 is 1 or 2 or 4 or 8)
            {
                double total = least + lambda * blocks * Av1Constants.FloorLog2(n + 1);
                if (total < bestTotal) (bestTotal, bestCount) = (total, n + 1);
            }
        }

        int bits = Av1Constants.FloorLog2(bestCount);
        foreach (var tile in tiles)
        {
            foreach (var (row, col, at) in tile.CdefLiterals)
            {
                int b = row * state.CdefCols + col, idx = 0;
                for (int i = 1; i < bestCount; i++)
                {
                    if (error[chosen[i].Y, 0, b] + error[chosen[i].Uv, 1, b] < error[chosen[idx].Y, 0, b] + error[chosen[idx].Uv, 1, b]) idx = i;
                }
                state.CdefIdx[b] = (sbyte)idx;
                tile.Symbols.Drop(at, 3 - bits);
                tile.Symbols.Patch(at + 3 - bits, idx, bits);
            }
        }
        return frame with
        {
            CdefBits = bits,
            CdefY = [.. chosen.Take(bestCount).Select(c => strengths[c.Y])],
            CdefUv = [.. chosen.Take(bestCount).Select(c => strengths[c.Uv])],
        };

        static int[] Repeat(int strength) => [strength, strength, strength, strength, strength, strength, strength, strength];
    }
}
