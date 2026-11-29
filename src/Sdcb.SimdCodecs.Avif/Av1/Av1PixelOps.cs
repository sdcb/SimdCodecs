namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// The pixel work a tile decoder hands off per block (intra prediction, palette, chroma from luma, the inverse
/// transform's add, inter prediction), behind one virtual call each, so the tile decoder's parsing stays free of the
/// sample type. <see cref="Create"/> picks the instantiation for the picture's planes (byte or ushort, see
/// <see cref="Px"/>).
/// </summary>
internal abstract class Av1PixelOps
{
    internal static Av1PixelOps Create(Av1SequenceHeader seq, Av1FrameHeader fh, Av1Picture pic, Av1FrameState st, Av1DecoderSession session) =>
        pic.BytePlanes
            ? new Av1PixelOps<byte>(seq, fh, pic, st, session)
            : new Av1PixelOps<ushort>(seq, fh, pic, st, session);

    internal abstract void ReturnScratch();

    internal abstract bool IsScaled(int refFrame);

    internal abstract void PredictInter(
        int plane, int x, int y, int w, int h, int candRow, int candCol, int miRow, int miCol, int miSize, int yMode,
        int motionMode, int compoundType, bool isInterIntra, int interIntraMode, bool wedgeInterIntra, int wedgeIndex,
        int wedgeSign, int maskType, bool useIntrabc, bool availU, bool availL, int numWarpSamples, ReadOnlySpan<int> warpCandList);

    internal abstract void PredictPalette(int plane, int startX, int startY, int txRelX4, int txRelY4, int txSz, ReadOnlySpan<int> palette, byte[] colorMap, int mapStride);

    internal abstract void PredictIntra(
        int plane, int bitDepth, bool enableIntraEdgeFilter, int x, int y, bool haveLeft, bool haveAbove,
        bool haveAboveRight, bool haveBelowLeft, int mode, int angleDelta, bool useFilterIntra, int filterIntraMode,
        bool isSmoothFilterType, int log2W, int log2H, int maxX, int maxY);

    internal abstract void PredictChromaFromLuma(
        int plane, int bitDepth, int subX, int subY, int startX, int startY, int txSz, int alpha, int maxLumaW, int maxLumaH);

    internal abstract void Reconstruct(
        Av1FrameHeader fh, int bitDepth, int plane, int segmentId, int currentQIndex, int txSz, int txType,
        ReadOnlySpan<int> quant, int eob, int x, int y, int[] dequantBuf, int[] residualBuf);
}

internal sealed class Av1PixelOps<T> : Av1PixelOps where T : unmanaged
{
    private readonly Av1Picture _pic;
    private readonly Av1InterPredict<T> _inter;

    internal Av1PixelOps(Av1SequenceHeader seq, Av1FrameHeader fh, Av1Picture pic, Av1FrameState st, Av1DecoderSession session)
    {
        Px.Check<T>();
        _pic = pic;
        _inter = new Av1InterPredict<T>(seq, fh, pic, st, session);
    }

    // The planes are read per call: a picture's plane set is fixed while its tiles decode (the post filters swap it
    // only afterwards), and the cast is cheap next to a block's work.
    private T[] Plane(int plane) => _pic.PlanesOf<T>()[plane];

    internal override void ReturnScratch() => _inter.ReturnScratch();

    internal override bool IsScaled(int refFrame) => _inter.IsScaled(refFrame);

    internal override void PredictInter(
        int plane, int x, int y, int w, int h, int candRow, int candCol, int miRow, int miCol, int miSize, int yMode,
        int motionMode, int compoundType, bool isInterIntra, int interIntraMode, bool wedgeInterIntra, int wedgeIndex,
        int wedgeSign, int maskType, bool useIntrabc, bool availU, bool availL, int numWarpSamples, ReadOnlySpan<int> warpCandList) =>
        _inter.PredictInter(plane, x, y, w, h, candRow, candCol, miRow, miCol, miSize, yMode, motionMode, compoundType,
            isInterIntra, interIntraMode, wedgeInterIntra, wedgeIndex, wedgeSign, maskType, useIntrabc, availU, availL,
            numWarpSamples, warpCandList);

    internal override void PredictPalette(int plane, int startX, int startY, int txRelX4, int txRelY4, int txSz, ReadOnlySpan<int> palette, byte[] colorMap, int mapStride) =>
        Av1IntraPred.PredictPalette(Plane(plane), _pic.PlaneStrides[plane], startX, startY, txRelX4, txRelY4, txSz, palette, colorMap, mapStride);

    internal override void PredictIntra(
        int plane, int bitDepth, bool enableIntraEdgeFilter, int x, int y, bool haveLeft, bool haveAbove,
        bool haveAboveRight, bool haveBelowLeft, int mode, int angleDelta, bool useFilterIntra, int filterIntraMode,
        bool isSmoothFilterType, int log2W, int log2H, int maxX, int maxY) =>
        Av1IntraPred.PredictIntra(Plane(plane), _pic.PlaneStrides[plane], bitDepth, enableIntraEdgeFilter, plane, x, y,
            haveLeft, haveAbove, haveAboveRight, haveBelowLeft, mode, angleDelta, useFilterIntra, filterIntraMode,
            isSmoothFilterType, log2W, log2H, maxX, maxY);

    internal override void PredictChromaFromLuma(
        int plane, int bitDepth, int subX, int subY, int startX, int startY, int txSz, int alpha, int maxLumaW, int maxLumaH) =>
        Av1IntraPred.PredictChromaFromLuma(Plane(0), _pic.PlaneStrides[0], Plane(plane), _pic.PlaneStrides[plane],
            bitDepth, subX, subY, startX, startY, txSz, alpha, maxLumaW, maxLumaH);

    internal override void Reconstruct(
        Av1FrameHeader fh, int bitDepth, int plane, int segmentId, int currentQIndex, int txSz, int txType,
        ReadOnlySpan<int> quant, int eob, int x, int y, int[] dequantBuf, int[] residualBuf) =>
        Av1Transform.Reconstruct(fh, bitDepth, plane, segmentId, currentQIndex, txSz, txType, quant, eob,
            Plane(plane), _pic.PlaneStrides[plane], x, y, dequantBuf, residualBuf);
}
