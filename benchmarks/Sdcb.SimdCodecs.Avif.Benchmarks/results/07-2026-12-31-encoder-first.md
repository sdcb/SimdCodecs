# 2026-12-31, Ryzen 7 5800X: the first AVIF encoder

**Recorded on a loaded machine.** Another job kept the CPU near 100%, so times are for orientation only: the same encode varied by about 25% between runs, wall-clock time by more. Sizes and BD-rates do not depend on the load. Measure the times again on an idle machine before drawing conclusions from them.

Microsoft Windows 10.0.26200, x64, AMD Ryzen 7 5800X, .NET 10.0.16, Vector256 = True, Vector512 = False, `DOTNET_TieredPGO=0`; libavif 1.4.2 with libaom 3.15.3. Ten CC0 photographs (the JPEG benchmark's masters scaled to about 0.5 MP); a drawn screen is listed apart and not in the mean. Both encoders get the same YCbCr planes, and our decoder (byte-exact with dav1d) scores both. BD-rate is against libaom speed 6 with `tune=psnr`: negative is smaller at equal quality.

## Stills, 4:2:0 8-bit, one thread

| Encoder | BD-rate PSNR-Y | BD-rate SSIM-Y | CPU ms / MP | screen, PSNR-Y |
|---|---:|---:|---:|---:|
| libaom speed 6, tune=psnr | 0 | 0 | 710 | 0 |
| libaom speed 8, tune=psnr | +6.7% | +10.3% | 226 | +19.9% |
| libaom speed 9, tune=psnr | +15.0% | +16.3% | 60 | +214.5% |
| libaom speed 6, default tune | +13.3% | +1.7% | 802 | +7.3% |
| our WebP, effort 4 | +24.7% | +21.1% | 103 | +155.2% |
| ours, effort 0 | +8.8% | +12.1% | 278 | +16.7% |
| ours, effort 1 | +6.3% | +9.9% | 343 | -3.7% |
| ours, effort 2 | +4.1% | +7.1% | 479 | -5.6% |
| ours, effort 3 | +0.0% | +3.0% | 742 | -5.1% |
| **ours, effort 4 (default)** | **-3.6%** | **-0.3%** | 1367 | -5.1% |

From a separate run (libaom speed 6 took 632 ms / MP in it):

| Encoder | BD-rate PSNR-Y | BD-rate SSIM-Y | CPU ms / MP |
|---|---:|---:|---:|
| ours, effort 5 | -5.2% | -2.1% | 1581 |
| ours, effort 6 | -7.7% | -4.9% | 4662 |
| ours, effort 7 | -8.6% | -5.7% | 5795 |

## Other formats, effort 4 against libaom speed 6 tune=psnr

| Content | BD-rate PSNR-Y | BD-rate SSIM-Y | CPU, ours / libaom, ms / MP | Wall, ours / libaom, ms / MP |
|---|---:|---:|---:|---:|
| 4:2:0 10-bit, 0.5 MP, one thread | -3.2% | -1.5% | 1103 / 941 | |
| 4:4:4 8-bit, 0.5 MP, one thread | -5.0% | -1.7% | 1459 / 1011 | |
| 4:2:0 8-bit, three photographs of 6 MP, 16 threads | -5.8% | -2.0% | 1429 / 589 | 474 / 528 |

## Lossless, 4:2:0 8-bit planes of about 0.3 MP

Size against libaom speed 6, mean of the ten photographs: effort 1 +2.4%, effort 4 -0.6%, effort 6 -1.5%; libaom speed 9 +6.0%.

## Animations, first 12 frames, effort 4, one thread

| Fixture | ours | ours, key frames only |
|---|---:|---:|
| anim-photo-fuji-1920x1080 (pan) | +4.4% | +975.5% |
| anim-mandelbrot-1280x720 (zoom) | +21.1% | +34.7% |
| anim-screen-testsrc2-1280x720 | +4.5% | +36.8% |

BD-rate PSNR-Y against a libaom speed 6 sequence. Ours predicts from the previous frame alone, by translation; the zoom shows what that costs.

## Quality scale

Mean bits per pixel / PSNR-Y / SSIM-Y in dB at the same number on each encoder's own scale:

| Quality | AVIF | libavif[aom] s6 | our WebP | our JPEG |
|---:|---:|---:|---:|---:|
| 20 | 0.06 / 28.7 / 6.4 | 0.13 / 30.6 / 8.2 | 0.29 / 32.6 / 9.5 | 0.41 / 31.9 / 9.3 |
| 40 | 0.24 / 33.0 / 9.6 | 0.31 / 33.5 / 10.7 | 0.46 / 34.8 / 11.3 | 0.63 / 33.9 / 11.3 |
| 60 (default) | 0.68 / 38.3 / 13.8 | 0.76 / 38.0 / 14.5 | 0.65 / 36.6 / 12.8 | 0.84 / 35.3 / 12.5 |
| 75 | 1.09 / 41.8 / 16.7 | 1.24 / 41.7 / 17.4 | 0.79 / 37.8 / 13.8 | 1.12 / 36.9 / 13.9 |
| 85 | 1.56 / 45.1 / 19.4 | 1.66 / 44.3 / 19.5 | 1.25 / 41.1 / 16.6 | 1.53 / 39.1 / 15.7 |
| 95 | 2.67 / 50.7 / 24.0 | 2.88 / 50.9 / 25.0 | 2.51 / 46.8 / 21.5 | 3.68 / 45.2 / 20.4 |

## Where the time goes

Stage timers in the encoder at effort 4, before the search was pruned: choosing levels (RDOQ and its costs) about 40%, screening modes 20%, intra prediction 20%, forward transforms 15%. Ranking the transform types by coefficient magnitude, screening directions coarse to fine, splitting by source variance and tabulating the end-of-block costs brought effort 4 from 4.6 to about 1.9 times libaom speed 6's CPU time for 2 points of BD-rate. Next: the decoder's directional and smooth predictors are scalar.
