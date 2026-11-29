# AVIF decode benchmark, 2026-11-29, M4 entropy and animation round (0566667)

Machine: AMD Ryzen 7 5800X 8-Core Processor, Windows 11 Pro 10.0.26200 x64, .NET 10.0.15, 16 logical CPUs, Vector128 / Vector256 true, Vector512 false. Competitors and conventions as in [the M4 results](2026-11-28-amd-ryzen-7-5800x-m4.md): libavif 1.4.2 with dav1d 1.5.5 in-process, Magick.NET in the multi-core table, medians in milliseconds.

This round took the four targets [the kernels round](2026-11-28-amd-ryzen-7-5800x-m4-kernels.md) left: entropy decoding, the deblocking edge logic, the scalar paths left in animations (inter prediction at frame edges, CDEF edge blocks), and the per-frame allocations of animations.

Commands, from the repository root (`dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- …`):

```
verify; single --reps 5; multi --reps 7 --magick; anim --reps 5; memory
DOTNET_TieredPGO=0 ablate --reps 5;  DOTNET_TieredPGO=0 ablate --anim --reps 3
baseline 9d68d3c + ab [--multi] [--anim]   (the cumulative A/B below; per-commit A/B against each predecessor)
```

## Summary

- **The round, same process against 9d68d3c (byte-identical output):** single core 0.79x to 0.89x the time on stills (PGO off; 0.82x to 0.90x with default PGO) and 0.76x to 0.81x on animations; 16 threads 0.84x to 0.91x on stills and 0.73x to 0.82x on animations.
- **Against libavif[dav1d], single core:** 1.69x to 2.95x its time on stills (was 1.96x to 2.75x), and on animations 1.04x (10-bit fuji), 2.32x and 3.04x (was 1.48x, 3.13x, 3.93x). On 16 threads: grids at 0.30x to 0.32x, the 10-bit alpha photo at 0.87x, night at 1.08x, the other single-item images 1.48x to 2.11x.
- **Animation peak memory** fell from 3x-10x dav1d's to 1.2x-3.1x: fuji 239 / 254 MB (1T / 16T) to 94 / 137 MB against dav1d's 75 / 80 MB.
- **The finding of the round:** the coefficient loop was not bound by the arithmetic decoder's dependency chain, as the last round concluded. Its Tier1 code kept the symbol decoder in memory (out of inlining budget in a huge method), spilled almost every local and turned every clamp into a branch (RyuJIT does not if-convert inside loops). Moved into a small static method with the decoder state in locals, the same arithmetic took 9-11% off every still.

## What changed

| Commit | Change | Single-core B/A (vs its predecessor) |
|---|---|---|
| 8c1f946 | Animation sessions reuse frame buffers: planes (and the motion field and segment map saved with them) are reference counted by the reference slots and the displayed output and go back to a session pool; post-filter planes, per-MI metadata and the projected motion field return when the frame is done; tile decoders rent their inter scratch | anim fuji 0.90, mandelbrot 0.99, screen 0.97; peak memory below |
| 72df352 | Deblocking: loops step from one transform edge to the next; levels and limits from per-frame tables; horizontal edges in 16-column bands walked row by row (the column-major walk missed L1 on every edge); vertical edges loaded as rows and transposed; 6/8/16-tap filters written out as tap sums | mangrove 0.96, almsee 0.93, teatro 0.95, carter 0.97, alpha 0.94; mandelbrot anim 0.93 |
| b691f64 | Fix: the integer-motion direct copy of 7986f2b never fired (it tested the low ten bits of a position that carries the 1/32 rounding offset; the phase is bits 6..9) | anim fuji 0.96, screen 0.94 |
| 0c86aec | Unscaled inter blocks whose taps reach past the frame edge copy their clamped source rectangle and run the vector kernels (2% of mandelbrot's samples took a quarter of its interpolation time in the scalar path) | anim mandelbrot 0.96, screen 0.96 |
| f830fdb | CDEF: edge blocks and 4:2:2's 4x8 chroma blocks on a padded vector kernel (a sentinel whose constrained difference is always 0 marks taps outside the frame); no direction search when the block has no primary strength | mangrove 0.93, teatro 0.95, alpha 0.96; animations 0.97 |
| 1fa4d04 | Coefficient base levels in a static loop: decoder state in locals updated by an inlined static Symbol4, one packed word per scan index (position, levels offset, context offsets, DC flag), table clamps, unconditional stores; Refill without the decoder's address; SymbolMaxBits derived from the bytes taken | 0.89 to 0.94 on every still; animations 0.93 to 0.94 |
| 3c0aa0e | Coefficient signs in the same kind of loop; equiprobable bits decoded without a branch | 0.95 to 0.97 |
| 0566667 | Palette colour order built from the (at most three) scored colours instead of a selection sort per sample | ui 0.93 to 0.96 |

Tried and dropped: branchless `ReadSymbol4` / `ReadBoolCdf` everywhere (5-10% slower: the three products move onto the chain; only the CDF update and coin-flip bits gained from masks); a local copy of the decoder inside the large `DecodeCoeffs` (slower: it cost the method its remaining inlines); table-driven clamps without fixing the register allocation (noise); a branchless search for the n-ary symbols (noise).

## Cumulative A/B (baseline 9d68d3c vs 0566667)

```
1T, DOTNET_TieredPGO=0                            A ms      B ms     B/A
perf-photo-mangrove-8192x6144-grid-8b.avif      1450.2    1144.7   0.789
perf-photo-almsee-4096x3072-grid-10b.avif        640.9     514.5   0.803
perf-photo-teatro-4096x2632-tiles-svt.avif       427.4     353.4   0.827
perf-photo-fuji-2560x1440-lossless-444.avif      702.0     626.4   0.892
perf-screen-ui-3840x2160-444-8b.avif             127.2     107.2   0.842
perf-photo-night-3840x2160-grain-10b.avif        494.8     428.1   0.865
perf-photo-carter-3840x2560-p2-12b-422.avif      588.0     481.6   0.819
perf-photo-fuji-2560x1440-alpha-10b.avif         209.5     176.1   0.841

1T, default PGO                                   A ms      B ms     B/A
perf-photo-mangrove-8192x6144-grid-8b.avif      1353.6    1114.2   0.823
perf-photo-almsee-4096x3072-grid-10b.avif        585.9     492.9   0.841
perf-photo-teatro-4096x2632-tiles-svt.avif       409.1     341.7   0.835
perf-photo-fuji-2560x1440-lossless-444.avif      691.4     619.8   0.896
perf-screen-ui-3840x2160-444-8b.avif             110.4      99.5   0.901
perf-photo-night-3840x2160-grain-10b.avif        456.6     408.9   0.896
perf-photo-carter-3840x2560-p2-12b-422.avif      543.8     476.4   0.876
perf-photo-fuji-2560x1440-alpha-10b.avif         204.8     168.2   0.821

16T                                               A ms      B ms     B/A
perf-photo-mangrove-8192x6144-grid-8b.avif       390.1     147.8   0.379   (A an outlier: ~210-240 ms in every other run)
perf-photo-almsee-4096x3072-grid-10b.avif         88.5      78.1   0.882
perf-photo-teatro-4096x2632-tiles-svt.avif        65.8      55.3   0.840
perf-photo-fuji-2560x1440-lossless-444.avif      206.0     182.6   0.886
perf-screen-ui-3840x2160-444-8b.avif              47.5      43.3   0.911
perf-photo-night-3840x2160-grain-10b.avif        146.4     125.4   0.857
perf-photo-carter-3840x2560-p2-12b-422.avif      149.2     129.7   0.869
perf-photo-fuji-2560x1440-alpha-10b.avif          61.7      52.6   0.853

Animations, every frame                           A ms      B ms     B/A
1T  anim-photo-fuji-1920x1080-30f-10b.avif       656.5     530.9   0.809
1T  anim-mandelbrot-1280x720-60f-inter.avif     1379.0    1087.9   0.789
1T  anim-screen-testsrc2-1280x720-24f-444.avif   384.8     293.0   0.761
16T anim-photo-fuji-1920x1080-30f-10b.avif       539.1     437.4   0.811
16T anim-mandelbrot-1280x720-60f-inter.avif     1091.6     891.7   0.817
16T anim-screen-testsrc2-1280x720-24f-444.avif   331.4     242.1   0.731
```

Unlike the last round, the 16-thread times of night, carter and alpha move too (0.85-0.87): their 16-thread time is one tile's entropy decode, which this round sped up.

## Single core (pinned to CPU 2, one thread on every decoder)

```
fixture                                       ours YUV  ours RGBA  dav1d YUV  dav1d RGBA   ratio  alloc MB
perf-photo-mangrove-8192x6144-grid-8b.avif      1092.5     1118.7      442.4       530.7   2.11x     461.6
perf-photo-almsee-4096x3072-grid-10b.avif        470.0      477.5      215.6       282.6   1.69x     120.8
perf-photo-teatro-4096x2632-tiles-svt.avif       335.1      343.4      134.7       153.5   2.24x      93.1
perf-photo-fuji-2560x1440-lossless-444.avif      584.3      602.2      257.4       263.4   2.29x      52.6
perf-screen-ui-3840x2160-444-8b.avif             121.2      109.4       34.2        37.1   2.95x     112.8
perf-photo-night-3840x2160-grain-10b.avif        392.9      383.0      161.6       207.3   1.85x     120.5
perf-photo-carter-3840x2560-p2-12b-422.avif      444.8      456.7      179.8       201.0   2.27x      95.2
perf-photo-fuji-2560x1440-alpha-10b.avif         148.5      163.2       65.5        86.3   1.89x      49.3
```

The machine ran cooler than for the kernels-round table (dav1d's own times are 5-15% lower); ui's ratio rose for that reason, while its A/B is 0.84-0.90.

## Multi-core (16T)

```
fixture                                       ours ms  dav1d ms   ratio  magick ms  alloc MB  ours MP/s  dav1d MP/s
perf-photo-mangrove-8192x6144-grid-8b.avif      180.8     562.4   0.32x     2071.8     462.0      278.4        89.5
perf-photo-almsee-4096x3072-grid-10b.avif        90.9     303.0   0.30x      634.5     120.8      138.5        41.5
perf-photo-teatro-4096x2632-tiles-svt.avif       65.9      41.4   1.59x      894.2      94.3      163.5       260.1
perf-photo-fuji-2560x1440-lossless-444.avif     183.7     104.2   1.76x      694.6      52.6       20.1        35.4
perf-screen-ui-3840x2160-444-8b.avif             43.2      20.5   2.11x      353.4     113.3      192.0       405.0
perf-photo-night-3840x2160-grain-10b.avif       120.3     110.9   1.08x      762.2     120.5       68.9        74.8
perf-photo-carter-3840x2560-p2-12b-422.avif     115.1      77.7   1.48x      986.2      95.2       85.4       126.6
perf-photo-fuji-2560x1440-alpha-10b.avif         44.7      51.3   0.87x      382.0      49.4       82.4        71.8
```

## Animated sequences (every frame to RGBA through the frame reader)

```
fixture                                      frames   ours 1T  dav1d 1T  ratio 1T   ours MT  dav1d MT  alloc MB
anim-photo-fuji-1920x1080-30f-10b.avif           30     456.3     440.9     1.04x     462.9     457.3     123.0
anim-mandelbrot-1280x720-60f-inter.avif          60    1031.9     444.7     2.32x     893.0     445.4      48.6
anim-screen-testsrc2-1280x720-24f-444.avif       24     284.8      93.5     3.04x     256.3     101.3      68.1
```

Allocations per full decode fell from 853 / 594 / 354 MB to 123 / 49 / 68 MB.

## Peak memory

Private commit above a warmed-up baseline, one decode, fresh process per cell, output included on both sides:

```
fixture                                       RGBA MB  ours 1T  dav1d 1T ours 16T dav1d 16T
perf-photo-mangrove-8192x6144-grid-8b.avif      192.0    401.9     267.8    366.7     272.7
perf-photo-almsee-4096x3072-grid-10b.avif        48.0    121.0      85.9    139.3      90.9
perf-photo-teatro-4096x2632-tiles-svt.avif       41.1    199.1      62.8    206.0      69.3
perf-photo-fuji-2560x1440-lossless-444.avif      14.1     65.7      27.6    181.9      32.9
perf-screen-ui-3840x2160-444-8b.avif             31.6    118.8      59.5    118.6      67.1
perf-photo-night-3840x2160-grain-10b.avif        31.6    129.4      85.1    201.3      91.6
perf-photo-carter-3840x2560-p2-12b-422.avif      37.5    167.3     100.3    225.3     107.9
perf-photo-fuji-2560x1440-alpha-10b.avif         14.1     64.0      37.5     87.8      48.2
anim-photo-fuji-1920x1080-30f-10b.avif            7.9     93.6      75.0    136.7      79.5
anim-mandelbrot-1280x720-60f-inter.avif           3.5     58.9      19.1     55.4      24.6
anim-screen-testsrc2-1280x720-24f-444.avif        3.5     73.6      32.8     71.2      38.4
```

Animations before this round: 238.7 / 254.2 (fuji), 120.2 / 172.0 (mandelbrot), 196.5 / 158.2 (screen). Stills are unchanged (the pool serves multi-frame sessions). What remains above dav1d: a 16-bit sample per 8-bit sample (mandelbrot, screen), the CDEF and loop-restoration output planes held beside the frame, and on stills at 16 threads the parse-ahead records of a whole tile.

## Where the time goes now (single core, `DOTNET_TieredPGO=0`, cases round-robin)

```
fixture                                      full   -intra   -inter      -tx     -lpf    -cdef      -lr   -grain   -color    parse
perf-photo-mangrove-8192x6144-grid-8b.avif   1173.9   1105.5   1168.9    996.2   1102.0   1178.8   1178.2   1198.4   1113.2    673.1
  share %                                             5.8%     0.4%    15.1%     6.1%    -0.4%    -0.4%    -2.1%     5.2%    42.7%
perf-photo-almsee-4096x3072-grid-10b.avif    503.8    464.3    504.0    422.5    465.1    505.3    502.1    506.4    481.5    311.6
  share %                                             7.9%    -0.0%    16.1%     7.7%    -0.3%     0.3%    -0.5%     4.4%    38.1%
perf-photo-teatro-4096x2632-tiles-svt.avif    363.7    329.9    351.8    313.7    337.0    341.3    345.3    368.3    351.7    200.4
  share %                                             9.3%     3.3%    13.8%     7.3%     6.2%     5.1%    -1.3%     3.3%    44.9%
perf-photo-fuji-2560x1440-lossless-444.avif    613.5    558.3    616.5    545.2    613.9    614.9    614.1    613.4    590.1    475.6
  share %                                             9.0%    -0.5%    11.1%    -0.1%    -0.2%    -0.1%     0.0%     3.8%    22.5%
perf-screen-ui-3840x2160-444-8b.avif        106.7     86.0    100.6     99.9    103.4    101.2    107.1    102.2     94.9     61.3
  share %                                            19.4%     5.7%     6.4%     3.1%     5.2%    -0.4%     4.2%    11.0%    42.5%
perf-photo-night-3840x2160-grain-10b.avif    402.4    378.6    407.1    372.9    378.4    404.6    405.1    360.2    392.0    248.2
  share %                                             5.9%    -1.2%     7.3%     5.9%    -0.5%    -0.7%    10.5%     2.6%    38.3%
perf-photo-carter-3840x2560-p2-12b-422.avif    469.8    431.5    469.3    395.3    432.2    466.4    472.4    472.8    463.9    289.7
  share %                                             8.1%     0.1%    15.9%     8.0%     0.7%    -0.6%    -0.6%     1.3%    38.3%
perf-photo-fuji-2560x1440-alpha-10b.avif    166.1    147.3    168.5    137.0    152.9    162.2    163.8    162.5    154.0     95.6
  share %                                            11.3%    -1.5%    17.5%     8.0%     2.3%     1.4%     2.2%     7.2%    42.4%

anim-photo-fuji-1920x1080-30f-10b.avif      532.4    505.7    451.9    499.4    522.9    507.7    513.0    527.8    440.1    309.2
  share %                                             5.0%    15.1%     6.2%     1.8%     4.6%     3.7%     0.9%    17.3%    41.9%
anim-mandelbrot-1280x720-60f-inter.avif    1068.9   1034.5    856.4    991.1    982.0    999.9   1065.2   1076.9   1004.8    541.1
  share %                                             3.2%    19.9%     7.3%     8.1%     6.5%     0.3%    -0.8%     6.0%    49.4%
anim-screen-testsrc2-1280x720-24f-444.avif    295.7    290.9    241.9    278.7    284.7    263.3    295.9    294.5    272.2    163.1
  share %                                             1.6%    18.2%     5.7%     3.7%    11.0%    -0.1%     0.4%     8.0%    44.9%
```

Deblocking is down to 6-8% of photos (was 7-11%), CDEF to 4.6-11% of animations. The entropy decode (`parse`) is still 38-49% of the time; it is faster in absolute terms (mangrove 837 to 673 ms), the rest shrank with it.

## Next targets

- Entropy decoding: the rest of parsing (mode info, partition, the per-transform symbols: transform type, eob, the end-of-block coefficient, the contexts around them) still runs inside large methods with the decoder state in memory; the static-loop treatment that fixed the coefficient loops applies there too.
- Inverse transform (11-17% of stills) and inter prediction (15-20% of animations; the hv filter multiplies 32-bit lanes where 16-bit multiply-adds would do).
- Memory: 8-bit content stored as 16-bit samples, CDEF / loop restoration writing to separate planes, and whole-tile parse-ahead records on stills at 16 threads.
