# AVIF decode benchmark, 2026-11-29, M4 8-bit round: byte planes, 16-bit-lane kernels (f4f376f)

Machine: AMD Ryzen 7 5800X 8-Core Processor, Windows 11 Pro 10.0.26200 x64, .NET 10.0.15, 16 logical CPUs, Vector128 / Vector256 true, Vector512 false. Competitors and conventions as in [the M4 results](2026-11-28-amd-ryzen-7-5800x-m4.md): libavif 1.4.2 with dav1d 1.5.5 in-process, Magick.NET in the multi-core table, medians in milliseconds.

This round followed [the second entropy round](2026-11-29-amd-ryzen-7-5800x-m4-parse2.md): 8-bit content decoded into byte planes, then the stages that still widened 8-bit samples to 32-bit lanes rewritten for 16-bit lanes (deblocking, the common inverse transforms), and the 8-bit colour conversion.

Commands, from the repository root (`dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- …`):

```
verify; single --reps 5; multi --reps 7 --magick; anim --reps 5; memory
DOTNET_TieredPGO=0 ablate --reps 5;  DOTNET_TieredPGO=0 ablate --anim --reps 3
baseline 3acdea1 + ab [--multi] [--anim]   (the kernel commits together; each one with ab --stage against its predecessor)
```

## Summary

- **Single core against libavif[dav1d]:** 1.50x to 2.22x its time on stills (was 1.55x to 2.56x), mangrove 1.86x -> 1.60x, ui 2.56x -> 2.14x, teatro 2.09x -> 1.86x; animations 0.97x (10-bit fuji, now faster than dav1d on one core), 2.00x and 2.22x (was 1.00x, 2.20x, 2.66x).
- **The kernel commits, same process against 3acdea1 (byte-identical output):** single core 0.86x (mangrove), 0.90x (ui), 0.92x (teatro) on 8-bit stills and 0.95x to 0.99x on the others (only deblocking is shared with 10 / 12 bits); 16 threads 0.89x (mangrove) and 0.93x (teatro); animations 0.92x to 1.00x.
- **On 16 threads:** grids at 0.29x to 0.38x dav1d's time, the 10-bit alpha photo 0.77x and night 0.91x; the other single-item images 1.26x to 1.74x (was 1.31x to 1.91x); the fuji animation 0.83x.
- **Peak memory of 8-bit content** fell by a quarter to over a third with byte planes (3acdea1): mangrove 402 / 361 -> 304 / 299 MB (1T / 16T, dav1d 268 / 273), teatro 150 / 158 -> 110 / 116, ui 119 / 119 -> 95 / 94, fuji lossless 66 / 98 -> 54 / 91, the mandelbrot animation 58 / 55 -> 39 / 40, the screen animation 73 / 75 -> 46 / 42. 10- and 12-bit content is unchanged.

## What changed

| Commit | Change | Effect (same process vs its predecessor) |
|---|---|---|
| 94c31ed..3acdea1 | 8-bit sequences decode into byte planes: every pixel kernel generic over the sample type (byte or ushort, the JIT compiles each apart), a virtual pixel-operations layer between the tile decoder's parsing and its sample type, byte-or-ushort plane sets through the post filters and the output; `AVIF_BYTE_PLANES=0` keeps ushort planes for comparison | vs e3a3a08: 8-bit peak memory -25% to -40% (above); time 0.90-0.98 on 8-bit content, 0.97-1.01 with ushort planes forced (the generic code costs nothing) |
| c0fb0f7 | `ab --stage CASE`: each rep also times both sides with one ablation case and reports the stage's own cost as the median of per-rep differences | tooling |
| 7917ce5 | Deblocking in 16-bit lanes (all bit depths fit), two edge segments of one filter length per call: vertical edges of two MI rows, horizontal edges of different columns; one kernel per length and direction, the length tests written as type comparisons the JIT folds at import (the earlier single kernel had exhausted its inlining budget, leaving the filters as calls) | LPF stage mangrove 121 -> 90 ms, almsee 64 -> 44, carter 39 -> 23; decode 0.94-0.99 |
| 36ae2a0 | 8x8 and 16x16 DCT / ADST of 8-bit content in 16-bit lanes: at bit depth 8 both clamp ranges are 16 bits, so the clamps are signed saturation (rotations as pmaddwd + saturating pack, add / subtract stages as paddsw / psubsw, rounding shifts as pmulhrsw); dequantization fused into the loads; generated butterfly networks | transform stage mangrove 202 -> 130 ms; decode mangrove 0.92, teatro 0.94 |
| f4f376f | 8-bit YCbCr -> RGBA rows 16 pixels per step on AVX2, arithmetic inline (the 128-bit kernel's arithmetic was a local function left as a call per 4 pixels) | colour stage mangrove 65 -> 37 ms, teatro 13 -> 6; decode 0.95-0.97 on 8-bit stills |

CDEF was already in 16-bit lanes and was left as it was.

## A/B of the kernel commits (baseline 3acdea1 vs f4f376f)

```
1T, DOTNET_TieredPGO=0                            A ms      B ms     B/A
perf-photo-mangrove-8192x6144-grid-8b.avif      1008.6     866.0   0.859
perf-photo-almsee-4096x3072-grid-10b.avif        473.4     461.7   0.975
perf-photo-teatro-4096x2632-tiles-svt.avif       317.8     290.8   0.915
perf-photo-fuji-2560x1440-lossless-444.avif      588.7     584.2   0.992
perf-screen-ui-3840x2160-444-8b.avif              96.9      86.7   0.895
perf-photo-night-3840x2160-grain-10b.avif        390.3     385.6   0.988
perf-photo-carter-3840x2560-p2-12b-422.avif      454.1     432.9   0.953
perf-photo-fuji-2560x1440-alpha-10b.avif         166.7     158.5   0.951

16T, rerun with the warmed-up harness (below)     A ms      B ms     B/A
perf-photo-mangrove-8192x6144-grid-8b.avif       132.6     118.2   0.891
perf-photo-almsee-4096x3072-grid-10b.avif         76.2      76.9   1.009
perf-photo-teatro-4096x2632-tiles-svt.avif        50.9      47.4   0.931
perf-photo-fuji-2560x1440-lossless-444.avif      163.1     161.7   0.992
perf-screen-ui-3840x2160-444-8b.avif              37.2      35.7   0.960
perf-photo-night-3840x2160-grain-10b.avif        120.9     118.3   0.978
perf-photo-carter-3840x2560-p2-12b-422.avif      118.2     116.7   0.988
perf-photo-fuji-2560x1440-alpha-10b.avif          48.7      46.5   0.956

animations 1T, DOTNET_TieredPGO=0                 A ms      B ms     B/A
anim-photo-fuji-1920x1080-30f-10b.avif           499.9     499.5   0.999
anim-mandelbrot-1280x720-60f-inter.avif          994.1     931.4   0.937
anim-screen-testsrc2-1280x720-24f-444.avif       246.8     227.7   0.923

animations 16T                                    A ms      B ms     B/A
anim-photo-fuji-1920x1080-30f-10b.avif           341.3     345.4   1.012
anim-mandelbrot-1280x720-60f-inter.avif          775.6     766.2   0.988
anim-screen-testsrc2-1280x720-24f-444.avif       189.6     182.9   0.965
```

The first 16-thread run gave mangrove 0.34 (A 378 ms, B 127), as in the last two rounds. That was not a speed-up but the harness: `ab` warmed each side up with one decode, and code that runs once per decode waits 30 calls for tier-up, so which side was still partly unoptimised depended on background-JIT timing (an A/A run gave B/A from 0.39 to 2.3 by process, with GC counts, pauses and page faults alike on both sides; 41 reps or `DOTNET_TieredCompilation=0` gave 0.99 to 1.01). `ab` now runs up to 32 untimed alternating decodes per side first (A/A afterwards: 0.95 to 1.04 on every still over three 16-thread runs, 0.99 to 1.02 on one core and on the animations), and the 16-thread table above is the rerun: mangrove 0.89. The other rows of the rerun matched the first run within noise. The multi-core table's own warm-up is still a single decode, which is likely why its mangrove figure has wandered between 160 and 200 ms while the warmed-up A/B times it at 118 to 132. The 10- and 12-bit stills share only the deblocking change; their 0.95-0.99 is within this session's noise of about ±5% on whole decodes.

## Single core (pinned to CPU 2, one thread on every decoder)

```
fixture                                       ours YUV  ours RGBA  dav1d YUV  dav1d RGBA   ratio  alloc MB
perf-photo-mangrove-8192x6144-grid-8b.avif       876.1      843.5      438.0       526.4   1.60x     389.6
perf-photo-almsee-4096x3072-grid-10b.avif        419.0      420.3      213.7       280.0   1.50x     120.8
perf-photo-teatro-4096x2632-tiles-svt.avif       290.4      282.7      132.4       151.6   1.86x      77.3
perf-photo-fuji-2560x1440-lossless-444.avif      564.4      585.8      258.3       264.4   2.22x      41.4
perf-screen-ui-3840x2160-444-8b.avif             110.0       82.5       33.7        38.5   2.14x      88.9
perf-photo-night-3840x2160-grain-10b.avif        357.7      351.4      161.8       205.5   1.71x     120.5
perf-photo-carter-3840x2560-p2-12b-422.avif      403.4      401.8      179.3       198.8   2.02x      95.2
perf-photo-fuji-2560x1440-alpha-10b.avif         132.8      151.6       65.4        85.8   1.77x      49.3
```

## Multi-core (16T)

```
fixture                                       ours ms  dav1d ms   ratio  magick ms  alloc MB  ours MP/s  dav1d MP/s
perf-photo-mangrove-8192x6144-grid-8b.avif      200.4     531.1   0.38x     1681.7     391.3      251.1        94.8
perf-photo-almsee-4096x3072-grid-10b.avif        82.3     282.8   0.29x      537.7     120.8      153.0        44.5
perf-photo-teatro-4096x2632-tiles-svt.avif       49.9      39.6   1.26x      874.7      78.5      216.0       272.2
perf-photo-fuji-2560x1440-lossless-444.avif     149.2      87.2   1.71x      671.2      41.4       24.7        42.3
perf-screen-ui-3840x2160-444-8b.avif             32.7      18.8   1.74x      339.4      89.4      253.6       440.6
perf-photo-night-3840x2160-grain-10b.avif        93.5     102.3   0.91x      740.9     120.5       88.7        81.1
perf-photo-carter-3840x2560-p2-12b-422.avif      94.3      67.7   1.39x      958.3      95.2      104.2       145.2
perf-photo-fuji-2560x1440-alpha-10b.avif         35.8      46.3   0.77x      372.0      49.4      103.0        79.6
```

## Animated sequences (every frame to RGBA through the frame reader)

```
fixture                                      frames   ours 1T  dav1d 1T  ratio 1T   ours MT  dav1d MT  alloc MB
anim-photo-fuji-1920x1080-30f-10b.avif           30     425.5     438.9     0.97x     365.9     438.8     122.9
anim-mandelbrot-1280x720-60f-inter.avif          60     867.3     434.7     2.00x     774.9     433.5      34.3
anim-screen-testsrc2-1280x720-24f-444.avif       24     205.8      92.6     2.22x     182.7     100.9      39.9
```

## Peak memory

Private commit above a warmed-up baseline, one decode, fresh process per cell, output included on both sides:

```
fixture                                       RGBA MB  ours 1T  dav1d 1T ours 16T dav1d 16T
perf-photo-mangrove-8192x6144-grid-8b.avif      192.0    304.0     268.2    299.4     272.9
perf-photo-almsee-4096x3072-grid-10b.avif        48.0    120.4      85.9    148.2      91.5
perf-photo-teatro-4096x2632-tiles-svt.avif       41.1    110.3      62.6    116.4      69.2
perf-photo-fuji-2560x1440-lossless-444.avif      14.1     53.8      27.4     91.3      32.9
perf-screen-ui-3840x2160-444-8b.avif             31.6     95.4      60.9     94.0      67.5
perf-photo-night-3840x2160-grain-10b.avif        31.6    128.1      84.8    172.8      91.8
perf-photo-carter-3840x2560-p2-12b-422.avif      37.5    166.5     100.4    192.6     107.9
perf-photo-fuji-2560x1440-alpha-10b.avif         14.1     65.5      38.3     77.9      48.1
anim-photo-fuji-1920x1080-30f-10b.avif            7.9     93.0      74.8    119.0      79.7
anim-mandelbrot-1280x720-60f-inter.avif           3.5     39.1      18.9     40.2      23.9
anim-screen-testsrc2-1280x720-24f-444.avif        3.5     46.0      33.3     41.7      38.0
```

What remains above dav1d on 8-bit content is mostly the CDEF output plane beside the deblocked frame and per-frame state; on 10 / 12 bits also the parse-ahead records of a tile on 16 threads.

## Where the time goes now (single core, `DOTNET_TieredPGO=0`, cases round-robin)

```
fixture                                      full   -intra   -inter      -tx     -lpf    -cdef      -lr   -grain   -color    parse
perf-photo-mangrove-8192x6144-grid-8b.avif    898.0    798.6    871.1    745.0    815.9    871.6    871.6    866.6    839.2    552.7
  share (full - case)                        100%     99.4     26.9    153.0     82.1     26.5     26.5     31.5     58.8    345.4
  share %                                            11.1%     3.0%    17.0%     9.1%     2.9%     2.9%     3.5%     6.5%    38.5%
perf-photo-almsee-4096x3072-grid-10b.avif    434.9    393.9    453.0    358.0    421.6    428.0    443.5    425.6    420.8    269.6
  share (full - case)                        100%     41.1    -18.1     76.9     13.3      7.0     -8.5      9.4     14.1    165.3
  share %                                             9.4%    -4.2%    17.7%     3.1%     1.6%    -2.0%     2.2%     3.2%    38.0%
perf-photo-teatro-4096x2632-tiles-svt.avif    295.9    260.7    297.4    254.8    281.0    282.6    291.7    301.3    287.0    170.8
  share (full - case)                        100%     35.2     -1.5     41.1     14.9     13.3      4.2     -5.4      8.9    125.1
  share %                                            11.9%    -0.5%    13.9%     5.0%     4.5%     1.4%    -1.8%     3.0%    42.3%
perf-photo-fuji-2560x1440-lossless-444.avif    589.2    533.4    588.5    520.2    590.7    590.8    590.4    588.9    564.7    439.0
  share (full - case)                        100%     55.8      0.6     69.0     -1.5     -1.6     -1.2      0.2     24.5    150.1
  share %                                             9.5%     0.1%    11.7%    -0.3%    -0.3%    -0.2%     0.0%     4.2%    25.5%
perf-screen-ui-3840x2160-444-8b.avif         89.0     76.5     85.8     85.3     89.0     89.8     88.2     90.1     83.1     54.7
  share (full - case)                        100%     12.5      3.2      3.6      0.0     -0.8      0.7     -1.2      5.9     34.2
  share %                                            14.0%     3.6%     4.1%     0.0%    -0.9%     0.8%    -1.3%     6.6%    38.5%
perf-photo-night-3840x2160-grain-10b.avif    373.1    333.2    370.1    329.4    356.1    363.7    368.8    326.4    365.5    223.0
  share (full - case)                        100%     39.9      3.0     43.7     17.0      9.4      4.2     46.7      7.5    150.1
  share %                                            10.7%     0.8%    11.7%     4.6%     2.5%     1.1%    12.5%     2.0%    40.2%
perf-photo-carter-3840x2560-p2-12b-422.avif    419.0    370.0    423.0    348.1    392.1    418.4    418.0    420.0    413.4    260.4
  share (full - case)                        100%     49.0     -4.0     70.9     26.9      0.6      1.0     -1.0      5.6    158.6
  share %                                            11.7%    -1.0%    16.9%     6.4%     0.2%     0.2%    -0.2%     1.3%    37.9%
perf-photo-fuji-2560x1440-alpha-10b.avif    147.4    125.6    149.3    124.2    135.1    147.0    143.0    147.9    140.2     85.2
  share (full - case)                        100%     21.8     -1.9     23.3     12.3      0.4      4.4     -0.5      7.2     62.2
  share %                                            14.8%    -1.3%    15.8%     8.4%     0.3%     3.0%    -0.3%     4.9%    42.2%

anim-photo-fuji-1920x1080-30f-10b.avif      502.8    478.7    424.6    473.3    500.7    481.5    496.3    497.0    410.8    283.1
  share (full - case)                        100%     24.2     78.2     29.5      2.1     21.4      6.5      5.9     92.0    219.7
  share %                                             4.8%    15.6%     5.9%     0.4%     4.3%     1.3%     1.2%    18.3%    43.7%
anim-mandelbrot-1280x720-60f-inter.avif     928.8    896.9    724.2    860.2    861.8    866.7    925.5    922.6    896.2    485.3
  share (full - case)                        100%     31.9    204.6     68.6     67.0     62.1      3.3      6.2     32.6    443.5
  share %                                             3.4%    22.0%     7.4%     7.2%     6.7%     0.4%     0.7%     3.5%    47.8%
anim-screen-testsrc2-1280x720-24f-444.avif    228.1    220.0    191.4    211.1    222.7    225.8    224.2    223.6    215.9    141.0
  share (full - case)                        100%      8.1     36.7     17.0      5.4      2.3      3.9      4.4     12.1     87.1
  share %                                             3.5%    16.1%     7.4%     2.4%     1.0%     1.7%     1.9%     5.3%    38.2%
```

Shares from switching a stage off in separate runs; the in-process stage costs of `ab --stage` are smaller for colour (mangrove 37 ms rather than 59: skipping the colour stage also skips the first writes into a fresh output buffer). The entropy decode (`parse`) is now 38-42% of most stills and 38-48% of animations.

## Next targets

- Entropy decoding remains the largest stage (see the previous round's notes).
- Deblocking: of mangrove's 90 ms about 50 ms are the edge decisions (transform sizes, skip and mode lookups, levels per edge); building the edge lists while blocks decode would remove most of it.
- Transform: 16x16 blocks still cost about 200 ns; 4x4, rectangular, identity and flipped transforms of 8-bit content still take the 32-bit path.
- Inter prediction on animations (16-22%): per-block work, as noted before.
