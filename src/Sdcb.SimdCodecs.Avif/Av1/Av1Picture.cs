using System.Buffers;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// A decoded AV1 picture holding Y (and optionally Cb, Cr) planes as 16-bit samples in [0, (1 &lt;&lt; BitDepth) - 1].
/// </summary>
internal sealed class Av1Picture : IDisposable
{
    internal int Width { get; }
    internal int Height { get; }
    internal int BitDepth { get; }
    internal int SubsamplingX { get; }
    internal int SubsamplingY { get; }
    internal bool Monochrome { get; }
    internal int ColorPrimaries { get; }
    internal int TransferCharacteristics { get; }
    internal int MatrixCoefficients { get; }
    internal bool FullRange { get; }
    internal int ChromaSamplePosition { get; }

    /// <summary>Padded buffer widths (aligned to MI grid = multiple of 8 for luma, 4 for 4:2:0 chroma).</summary>
    internal int[] PlaneStrides { get; }
    internal int[] PlaneHeights { get; }
    internal int[] PlaneLengths { get; }
    /// <summary>
    /// The planes: <c>byte[][]</c> for an 8-bit sequence (when <see cref="BytePlanesEnabled"/>), <c>ushort[][]</c>
    /// otherwise. Pixel code takes them through <see cref="PlanesOf{T}"/> with T the sample type (see <see cref="Px"/>).
    /// </summary>
    private Array _planes;

    /// <summary>
    /// Whether 8-bit sequences store byte planes (the default); ushort planes for every bit depth when false, which
    /// <c>AVIF_BYTE_PLANES=0</c> selects for comparisons. The output is the same either way.
    /// </summary>
    internal static bool BytePlanesEnabled = Environment.GetEnvironmentVariable("AVIF_BYTE_PLANES") != "0";

    /// <summary>Whether the planes hold bytes (8-bit sequence) rather than ushorts.</summary>
    internal bool BytePlanes => _planes is byte[][];

    /// <summary>The planes as <typeparamref name="T"/>[][] (T the sample type the picture stores).</summary>
    internal T[][] PlanesOf<T>() where T : unmanaged => (T[][])_planes;

    /// <summary>The planes, every element an array of samples (byte[] or ushort[]).</summary>
    internal Array[] RawPlanes => (Array[])_planes;

    internal int PlaneCount => ((Array[])_planes).Length;

    internal bool PlanesPooled { get; private set; }

    /// <summary>
    /// The session pool the planes came from, when the picture belongs to a multi-frame session: its planes go back
    /// to the pool when the last holder (a reference slot, or the session's displayed output) lets go of it.
    /// </summary>
    internal Av1PlanePool? Pool { get; }
    private int _holders;

    internal Av1Picture(Av1SequenceHeader seq, Av1FrameHeader fh, Av1PlanePool pool) : this(seq, fh, pooled: false, pool) { }

    internal Av1Picture(Av1SequenceHeader seq, Av1FrameHeader fh, bool pooled = true) : this(seq, fh, pooled, null) { }

    private Av1Picture(Av1SequenceHeader seq, Av1FrameHeader fh, bool pooled, Av1PlanePool? pool)
    {
        Width = fh.UpscaledWidth;
        Height = fh.FrameHeight;
        BitDepth = seq.BitDepth;
        SubsamplingX = seq.SubsamplingX;
        SubsamplingY = seq.SubsamplingY;
        Monochrome = seq.Monochrome;
        ColorPrimaries = seq.ColorPrimaries;
        TransferCharacteristics = seq.TransferCharacteristics;
        MatrixCoefficients = seq.MatrixCoefficients;
        FullRange = seq.ColorRangeFull;
        ChromaSamplePosition = seq.ChromaSamplePosition;

        int numPlanes = seq.NumPlanes;
        PlaneStrides = new int[numPlanes];
        PlaneHeights = new int[numPlanes];
        PlaneLengths = new int[numPlanes];
        bool bytes = seq.BitDepth == 8 && BytePlanesEnabled;
        _planes = bytes ? new byte[numPlanes][] : new ushort[numPlanes][];
        PlanesPooled = pooled;
        Pool = pool;

        int sbPx = seq.Use128x128Superblock ? 128 : 64;
        int miWidthPx = Math.Max(((fh.MiCols * 4) + sbPx - 1) & ~(sbPx - 1), fh.UpscaledWidth);
        int miHeightPx = ((fh.MiRows * 4) + sbPx - 1) & ~(sbPx - 1);

        for (int p = 0; p < numPlanes; p++)
        {
            int sx = p == 0 ? 0 : seq.SubsamplingX;
            int sy = p == 0 ? 0 : seq.SubsamplingY;
            int stride = (miWidthPx + sx) >> sx;
            int height = (miHeightPx + sy) >> sy;
            int len = stride * height;
            PlaneStrides[p] = stride;
            PlaneHeights[p] = height;
            PlaneLengths[p] = len;
            // Coded samples are all written by reconstruction; the padding past them is read by the post filters'
            // edge handling, so it starts at zero as a new array would.
            if (bytes)
                PlanesOf<byte>()[p] = NewPlane<byte>(len, pooled, pool, clear: true);
            else
                PlanesOf<ushort>()[p] = NewPlane<ushort>(len, pooled, pool, clear: true);
        }
    }

    private static T[] NewPlane<T>(int len, bool pooled, Av1PlanePool? pool, bool clear) where T : unmanaged
    {
        if (pool is not null)
            return pool.Rent<T>(len, clear);
        if (pooled)
        {
            var buf = ArrayPool<T>.Shared.Rent(len);
            if (clear)
                buf.AsSpan(0, len).Clear();
            return buf;
        }
        return new T[len];
    }

    /// <summary>A set of planes shaped like this picture's (same sample type and lengths), from its pool or the shared one.</summary>
    internal Array RentPlanesLike()
    {
        if (BytePlanes)
        {
            var arr = new byte[PlaneCount][];
            for (int p = 0; p < arr.Length; p++)
                arr[p] = NewPlane<byte>(PlaneLengths[p], pooled: true, Pool, clear: false);
            return arr;
        }
        var arr16 = new ushort[PlaneCount][];
        for (int p = 0; p < arr16.Length; p++)
            arr16[p] = NewPlane<ushort>(PlaneLengths[p], pooled: true, Pool, clear: false);
        return arr16;
    }

    /// <summary>Gives back planes from <see cref="RentPlanesLike"/> (or a picture's) to this picture's pool or the shared one.</summary>
    internal void ReturnPlanesLike(Array planes)
    {
        if (Pool is { } pool)
            pool.ReturnPlanes(planes);
        else
            ReturnShared(planes);
    }

    /// <summary>Returns every plane to the shared array pool and empties the slots.</summary>
    internal static void ReturnShared(Array planes)
    {
        if (planes is byte[][] b)
            ReturnShared(b);
        else
            ReturnShared((ushort[][])planes);
    }

    private static void ReturnShared<T>(T[][] planes) where T : unmanaged
    {
        for (int p = 0; p < planes.Length; p++)
        {
            if (planes[p] is { Length: > 0 } buf)
            {
                ArrayPool<T>.Shared.Return(buf);
                planes[p] = [];
            }
        }
    }

    internal void TakePlanes(Array planes, bool pooled)
    {
        if (planes.GetType() != _planes.GetType())
            throw new InvalidOperationException("Planes of another sample type.");
        _planes = planes;
        PlanesPooled = pooled;
    }

    internal int OutputPlaneWidth(int plane) => plane == 0 ? Width : (Width + SubsamplingX) >> SubsamplingX;
    internal int OutputPlaneHeight(int plane) => plane == 0 ? Height : (Height + SubsamplingY) >> SubsamplingY;

    /// <summary>One more holder (a reference slot or the displayed output) of a session-pooled picture.</summary>
    internal void Retain()
    {
        if (Pool is not null)
            _holders++;
    }

    /// <summary>
    /// A holder lets go; the last one hands the planes back to the session pool. Planes are emptied, so a stray reader
    /// fails on an index check rather than reading a recycled frame.
    /// </summary>
    internal void Release()
    {
        if (Pool is not null && --_holders == 0)
        {
            Pool.ReturnPlanes(_planes);
            if (Saved is not null)
            {
                foreach (var a in Saved)
                    Pool.Return(a);
                Saved = null;
            }
        }
    }

    /// <summary>
    /// Arrays a reference slot saved with this picture (motion field, segment map): every slot that holds the picture
    /// holds these too, so they go back to the pool with the planes.
    /// </summary>
    internal Array[]? Saved { get; set; }

    internal Av1Picture Clone()
    {
        var copy = new Av1Picture(this);
        for (int p = 0; p < PlaneCount; p++)
            Array.Copy(RawPlanes[p], copy.RawPlanes[p], PlaneLengths[p]);
        return copy;
    }

    public void Dispose()
    {
        if (PlanesPooled)
        {
            PlanesPooled = false;
            ReturnShared(_planes);
        }
    }

    private Av1Picture(Av1Picture src)
    {
        Width = src.Width;
        Height = src.Height;
        BitDepth = src.BitDepth;
        SubsamplingX = src.SubsamplingX;
        SubsamplingY = src.SubsamplingY;
        Monochrome = src.Monochrome;
        ColorPrimaries = src.ColorPrimaries;
        TransferCharacteristics = src.TransferCharacteristics;
        MatrixCoefficients = src.MatrixCoefficients;
        FullRange = src.FullRange;
        ChromaSamplePosition = src.ChromaSamplePosition;
        PlaneStrides = (int[])src.PlaneStrides.Clone();
        PlaneHeights = (int[])src.PlaneHeights.Clone();
        PlaneLengths = (int[])src.PlaneLengths.Clone();
        PlanesPooled = false;
        Pool = src.Pool;
        bool bytes = src.BytePlanes;
        int n = src.PlaneCount;
        _planes = bytes ? new byte[n][] : new ushort[n][];
        for (int p = 0; p < n; p++)
        {
            if (bytes)
                PlanesOf<byte>()[p] = NewPlane<byte>(src.PlaneLengths[p], pooled: false, Pool, clear: false);
            else
                PlanesOf<ushort>()[p] = NewPlane<ushort>(src.PlaneLengths[p], pooled: false, Pool, clear: false);
        }
    }
}
