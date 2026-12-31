# Sdcb.SimdCodecs.Avif.Benchmarks

End-to-end AVIF decode and encode benchmarks. Decode compares `Sdcb.SimdCodecs.Avif` (from M1 onward) against `libavif` (`dav1d`, in-process via P/Invoke) and `Magick.NET`, on the same in-memory byte array.

## Prerequisites

- Fetch the AVIF fixtures: `bash tests/Sdcb.SimdCodecs.Tests/Oracle/avif/fetch.sh` (or point `AVIF_INPUTS` at a folder of `.avif` files).
- Native libraries (`avif.dll`, `dav1d.dll`, `aom.dll`, `SvtAv1Enc.dll`) are copied automatically from `C:\_\3rd\vcpkg\installed\x64-windows\bin` (override with `-p:AvifNativeSource=...`).

## Usage

```bash
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- info
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- --filter *AvifDecodeBenchmarks*
```

The same-process A/B used for every optimisation (see the repository's `benchmarks/README.md`):

```bash
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- baseline HEAD      # build the commit to compare against
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- ab [--multi] [--anim] [--stage CASE] [--gcstats] [--output-changed]
```

`ab` refuses to time a fixture whose two sides decode to different pixels. `--output-changed` is for a change that alters the output on purpose (the colour step, say): those rows are timed anyway and marked `*`.

Both sides are warmed up with up to 32 alternating decodes each (30 s per fixture at most) before the timed reps, so neither side is timed while its once-per-decode code is still waiting for tier-up.

Peak memory, ours vs libavif[dav1d] (a fresh child process per fixture, decoder and thread count; private commit above a warmed-up baseline, output buffer included on both sides):

```bash
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- memory [--fixtures RE]
```

Encoding, ours vs libavif[aom] on the same planes: BD-rate (PSNR-Y, SSIM-Y) over a quality sweep, CPU and wall-clock time. The photographs are the JPEG benchmark's corpus masters (or point `AVIF_ENCODE_CORPUS` at a folder of PNG files):

```bash
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- encode [--efforts 1,4,6] [--speeds 6,8] [--sub 444] [--depth 10] [--mp 6 --threads 16] [--webp]
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- encode --lossless | --quality | --anim
dotnet run --project benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks -c Release -- encode --tune "4:TxDepth=1,KeepBelow=0;4:LumaModes=2"   # an effort with search settings replaced
```

## Results

Result files are numbered in the order they were recorded (`NN-YYYY-MM-DD-topic.md`, oldest `01`), so a name sort is chronological; the machine is in each file's header. The list below is newest first.

- [2026-12-31, Ryzen 7 5800X, the first encoder](results/07-2026-12-31-encoder-first.md): BD-rate and CPU time by effort against libaom, 10-bit, 4:4:4, lossless, animations, the quality scale (recorded on a loaded machine: sizes hold, times are for orientation).
- [2026-12-13, Ryzen 7 5800X, bilinear chroma, full H.273 matrices, native region decode](results/06-2026-12-13-colour-region.md): the colour step's cost and the whole-decode A/B, single image and animation.
- [2026-11-29, Ryzen 7 5800X, M4 8-bit round: byte planes, 16-bit-lane kernels](results/05-2026-11-29-m4-lowbd.md): 8-bit content in byte planes, deblocking in 16-bit lanes two segments per call, 8x8 / 16x16 transforms of 8-bit content in 16-bit lanes with fused dequantization, AVX2 colour rows; `ab --stage`; A/B, refreshed tables, peak memory, ablation.
- [2026-11-29, Ryzen 7 5800X, M4 second entropy round, records and LR memory](results/04-2026-11-29-m4-parse2.md): coefficient loop per class and stride with packed level bytes and vector CDF updates, in-place loop restoration, chunked varint parse-ahead records, 8-row transform rounding; dropped multiply-add inter kernels; cumulative and per-commit A/B, refreshed tables, peak memory, ablation.
- [2026-11-29, Ryzen 7 5800X, M4 entropy and animation round](results/03-2026-11-29-m4-entropy.md): coefficient loops with the decoder in registers, deblocking edge logic, inter and CDEF edge blocks, animation buffer pooling; cumulative and per-commit A/B, refreshed tables, peak memory, ablation.
- [2026-11-28, Ryzen 7 5800X, M4 kernels round](results/02-2026-11-28-m4-kernels.md): deblocking, dequantization, 12-bit transform, loop restoration, warp, Paeth / CfL and colour kernels; cumulative and per-commit A/B, refreshed tables, ablation.
- [2026-11-28, Ryzen 7 5800X, M4](results/01-2026-11-28-m4-first.md): single-core, multi-core (with Magick.NET), animations, peak memory, stage timers, ablation, and the A/B history of the M4 round.
