# Sdcb.SimdCodecs.Avif

Pure-managed AVIF decoder and encoder for .NET 10. Reads ISOBMFF containers (ISO/IEC 14496-12), the HEIF / AVIF item and sequence models (ISO/IEC 23008-12, MIAF 23000-22, AOM AVIF v1.1.0), and decodes AV1 bitstreams (AOM AV1 Bitstream & Decoding Process Specification).

## Encoding

```csharp
byte[] avif = AvifEncoder.Encode(rgba, width, height, PixelFormat.Rgba32);                                   // quality 60, effort 4, 4:2:0
byte[] exact = AvifEncoder.Encode(rgba, width, height, PixelFormat.Rgba32, new() { Lossless = true });
byte[] hdr = AvifEncoder.Encode(rgb48, width, height, PixelFormat.Rgb48, new() { BitDepth = 10, Color = new() { Primaries = ColorPrimaries.BT2020, Transfer = TransferFunction.Pq } });
byte[] avis = AvifEncoder.EncodeAnimation(frames, width, height, PixelFormat.Rgb24, new() { LoopCount = 0 });
```

The encoder covers 8, 10 and 12 bits in 4:2:0, 4:2:2, 4:4:4 and 4:0:0, lossy and lossless; straight or premultiplied alpha; ICC, Exif, XMP, orientation (`irot` / `imir`) and `clli`; and `avis` animations with inter prediction from the previous frame, an alpha track, per-frame durations and a loop count. `EncodePlanes` stores YCbCr planes without a colour conversion. RGB is converted in full range by BT.601, BT.2020 for BT.2020 primaries, or stored as GBR when lossless.

It searches partitions, intra and inter modes, chroma from luma, filter intra, palettes, and transform sizes and types by rate and distortion, with rate-distortion optimised quantization, and picks deblocking and CDEF strengths by the error they leave. Prediction, reconstruction and every coding context are the decoder's own code, so what the encoder reconstructs is what a decoder shows: the tests compare every plane with ours and with libavif + dav1d. The bytes depend on neither the vector tier (Vector256, Vector128, scalar) nor the number of threads. What it does not do, and how it compares with libaom, is in [docs/known-gaps/avif.md](https://github.com/sdcb/SimdCodecs/blob/main/docs/known-gaps/avif.md) (in Chinese).

## Decoder status (M3)

Complete still-image and animated AVIF decoder integrated into the `Sdcb.SimdCodecs` facade (`AvifImageDecoder` implementing `IImageDecoder`, `IPlanarImageDecoder`, and `IMultiFrameImageDecoder`). Supports AV1 Profiles 0, 1 and 2 (8-, 10- and 12-bit; 4:2:0, 4:2:2, 4:4:4 and 4:0:0; lossless WHT), Intra + full Inter prediction (8-tap / 4-tap subpel filters, scaled references, temporal motion field projection, global and local warped motion, OBMC, compound average / distance / wedge / diff-weighted / inter-intra, `show_existing_frame`, 8-slot reference store with saved CDFs), Palette, IntraBC, Superres (§7.16), Film Grain synthesis (§7.18.3), Segmentation, Delta-Q / Delta-LF, Quantization Matrices, Multi-tile, Deblocking, CDEF, and Wiener / SGR Loop Restoration. Container support covers `av01`, `grid`, `iden`, `iovl` overlay, layered scalable `a1lx` / `a1op`, animated `avis` sequences (`moov` / `trak` / `stbl` + synchronized `auxv` alpha track, variable `stts` durations, `elst` loop counts, `stss` random-access keyframe seek via `ImageDecoder.Open` / `TryOpenFrames`), straight and premultiplied `auxl` alpha, `clap` / `irot` / `imir` transforms, `colr` (nclx & ICC) + `clli`, HDR PQ / HLG 16-bit output, ISO/IEC 21496-1 `tmap` gain maps (dual-path linear HDR floats + SDR base), and Exif / XMP / `thmb` metadata. All 40/40 fixtures (35 stills + 5 animated sequences, 181 frames total) in `Fixtures/avif/avif-golden.tsv` match `libavif 1.4.2 + dav1d 1.5.5` plane-for-plane with zero bit error.

Planned milestones:

- **M1 (Core still decode — done):** AV1 Profile 0 (Main, 8- and 10-bit, 4:2:0 and 4:0:0), single-item `av01` and `grid`, `av1C`, `colr`, `clap` / `irot` / `imir`, `auxl` alpha, Exif / XMP / `thmb` — byte-exact decoded Y / Cb / Cr / Alpha planes against pinned `libavif 1.4.2 + dav1d 1.5.5`.
- **M2 (All still variants + facade — done):** AV1 Profile 1 & 2 (4:4:4, 4:2:2, 12-bit), Palette, IntraBC, Superres, Film Grain, Segmentation / Delta-Q / QM, Multi-tile; `iovl` / `iden`, `prem` premultiplied alpha, HDR (PQ / HLG) and ISO 21496-1 Gain Map (`tmap`); `IImageDecoder` / `IPlanarImageDecoder` facade integration, NativeAOT & Mono Wasm smoke tests, 300k fuzz soak.
- **M3 (Inter + layered + animated `avis` — done):** Full AV1 inter decoding (motion compensation, warped motion, OBMC, compound modes, reference management), layered scalable `a1lx` / `a1op`, ISOBMFF `moov` / `trak` / `stbl` animated sequence parsing with auxiliary alpha track, and `IMultiFrameImageDecoder.TryOpenFrames` (40/40 goldens bit-exact + 300k fuzz soak).
- **M4 (SIMD & concurrency — in progress):** AVX2 / Vector128 / scalar kernels (identical across every tier), tile / grid parallelism, direct-to-output low-memory conversion, measured against `libavif[dav1d]` in the same process. Native region decode is done: `DecodeOptions.Region` decodes only the grid cells the region needs (those it covers, plus the cells within 4 pixels of it whose chroma its edge pixels interpolate) and converts only its pixels; a scale boxes the stored pixels its region covers.

## Output contract

AV1 decoding is integer-arithmetic and deterministic (including Superres and Film Grain synthesis): the Y / Cb / Cr / Alpha planes of every coded image and frame equal the pinned reference decoder's samples bit for bit (`libavif 1.4.2 + dav1d 1.5.5`; see `tests/Sdcb.SimdCodecs.Tests/Oracle/avif/README.md`). Every vector kernel has a scalar twin and every tier (Vector256, Vector128, scalar; x64 and arm64) produces identical output.

## Colour conversion

YCbCr → RGB follows ITU-T H.273 from the `colr` nclx box (else the AV1 sequence header): BT.709, BT.601 / BT.470 / SMPTE 170M, FCC, SMPTE 240M, BT.2020 non-constant luminance, the chromaticity-derived non-constant luminance matrix (KR / KB from the colour primaries, equations 39 to 44), GBR (identity), YCgCo and the lossless YCgCo-R (`matrix_coefficients` 16 and 17), in limited and full range. The constant-luminance and nonlinear systems (`matrix_coefficients` 10, 11, 13, 14 and 15) fail with `InvalidDataException` rather than decode to wrong colours. A monochrome picture converts its luma alone, whatever the matrix.

Subsampled chroma is interpolated bilinearly at each luma position, honouring `chroma_sample_position` for 4:2:0: centred (0) takes ¼ / ¾ of the two nearest chroma samples per axis, co-sited (2) takes the sample itself on even positions and the mean of two on odd ones, and vertical (1) is co-sited horizontally only; 4:2:2 is centred. The two axes' weights are multiplied and rounded once, the canvas edge repeats its last sample, and a grid interpolates across its cells' seams as the composed canvas would. The renderer's output is within one code value of `libavif`'s `avifImageYUVToRGB` (bilinear, its own arithmetic) in full range and two in limited range, where the limited-range gain magnifies the rounding of the interpolated chroma; `AvifRgbOracleTests` checks this on random planes and real fixtures (libavif interpolates every `chroma_sample_position` as centred, so only position 0 is compared).
