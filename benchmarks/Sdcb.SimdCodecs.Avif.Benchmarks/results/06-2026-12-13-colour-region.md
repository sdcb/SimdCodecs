# 2026-12-13, Ryzen 7 5800X: bilinear chroma, full H.273 matrices, native region decode

AMD Ryzen 7 5800X (8C/16T), Windows 11 Pro 10.0.26200, .NET 10.0.16, AVX2 (no AVX-512). libavif 1.4.2 (dav1d 1.5.5).

## What changed

- Subsampled chroma is upsampled bilinearly (quarter weights per axis, one rounding), honouring `chroma_sample_position`; before, it was nearest-neighbour. Grid cells interpolate across seams.
- Matrices: Identity, YCgCo, YCgCo-R (16 / 17) and chromaticity-derived (12) were added. Monochrome always takes the YCbCr path.
- Region decode is native: only the cells the region (plus a 4-pixel chroma margin) touches are decoded, and a grid without alpha streams cell rows through a dependency scheduler.

Rows marked `*` decode to different RGB on the two sides (`ab --output-changed`); the planes are unchanged, only the colour step differs.

## A/B against dc124eb (whole decode)

```
A/B (1T CPU 2; median of 7 alternating reps, ms):
fixture                                           A ms      B ms     B/A   A color   B color     B/A
perf-photo-mangrove-8192x6144-grid-8b.avif *     843.6     873.9   1.036      32.3      60.8   1.880
perf-photo-almsee-4096x3072-grid-10b.avif *      454.1     437.7   0.964      15.1      31.1   2.052
perf-photo-teatro-4096x2632-tiles-svt.avif *     287.1     291.3   1.015       0.3      11.1  34.610
perf-photo-fuji-2560x1440-lossless-444.avif      581.1     580.2   0.999      25.1      27.5   1.093
perf-screen-ui-3840x2160-444-8b.avif              83.5      83.8   1.003       5.3       5.4   1.021
perf-photo-night-3840x2160-grain-10b.avif *      368.6     357.9   0.971       4.8      11.5   2.372
perf-photo-carter-3840x2560-p2-12b-422.avif *     418.3     415.7   0.994      -6.2      15.1  -2.421
perf-photo-fuji-2560x1440-alpha-10b.avif *       152.5     143.7   0.942      -3.1      13.6  -4.311

A/B (16T; median of 7 alternating reps, ms):
fixture                                           A ms      B ms     B/A   A color   B color     B/A
perf-photo-mangrove-8192x6144-grid-8b.avif *     118.0     118.5   1.004       1.7      10.1   5.807
perf-photo-almsee-4096x3072-grid-10b.avif *       77.9      72.6   0.932       2.3       7.0   3.094
perf-photo-teatro-4096x2632-tiles-svt.avif *      45.5      46.1   1.014       1.4       4.5   3.126
perf-photo-fuji-2560x1440-lossless-444.avif      161.1     160.3   0.995       6.5       6.3   0.971
perf-screen-ui-3840x2160-444-8b.avif              29.7      29.8   1.004       2.3       2.5   1.102
perf-photo-night-3840x2160-grain-10b.avif *      101.5      87.3   0.860       5.0       1.2   0.241
perf-photo-carter-3840x2560-p2-12b-422.avif *     104.6      93.5   0.895       2.6       5.4   2.063
perf-photo-fuji-2560x1440-alpha-10b.avif *        40.9      34.1   0.833      -0.7       2.5  -3.591

A/B (1T CPU 2; median of 5 alternating reps, ms):
fixture                                           A ms      B ms     B/A
anim-photo-fuji-1920x1080-30f-10b.avif *         442.0     454.1   1.027
anim-mandelbrot-1280x720-60f-inter.avif *        845.0     867.0   1.026
anim-screen-testsrc2-1280x720-24f-444.avif       200.3     201.5   1.006
```

The colour columns are the `--stage -color` ablation (whole decode minus a decode with the colour step off); small or negative values are within the noise of two whole-decode medians.

## Reading

- Bilinear chroma costs about twice the nearest-neighbour colour step on one thread (mangrove 32 → 61 ms, about +3.6 % of the whole decode). The 4:4:4 fixtures, which do no upsampling, are unchanged.
- On 16 threads the whole decode is neutral or faster. The new render path (grid cells rendered as soon as their neighbours are decoded, the colour step parallel by rows) is the likely reason; this run did not attribute it by ablation.
