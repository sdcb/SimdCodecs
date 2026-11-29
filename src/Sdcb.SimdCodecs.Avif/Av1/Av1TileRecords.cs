using System.Buffers;

namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// What the parse pass of a tile leaves for its reconstruction pass (<see cref="Av1TileDecoder"/> in
/// <c>Parse</c> / <c>Recon</c> mode): one <see cref="BlockRecord"/> per coded block in decode order, grouped by
/// superblock, one <see cref="TxRecord"/> per transform block that reads coefficients, and the nonzero coefficients
/// themselves. Entropy decoding never depends on reconstructed samples, so a tile can be parsed straight through and
/// reconstructed afterwards, superblock rows in a wavefront on several threads.
/// </summary>
internal sealed class Av1TileRecords : IDisposable
{
    internal readonly int MiRowStart, MiRowEnd, MiColStart, MiColEnd;
    internal readonly int SbSize4, SbRows, SbCols;

    /// <summary>First block of each superblock (raster order within the tile); entry SbRows * SbCols ends the list.</summary>
    internal readonly int[] SbBlockStart;

    /// <summary>
    /// Superblocks parsed so far (raster order), published after their records are complete, so a reconstruction
    /// worker can follow the parse pass superblock by superblock.
    /// </summary>
    internal readonly Av1Progress Parsed = new();

    // Records go into chunks that never move once allocated: a reconstruction worker reads them while the parse pass
    // adds more, and a store that grew by copying had to keep every outgrown array until the frame ended (and the
    // pool's power-of-two rounding on top), about twice the records themselves at the peak.
    internal readonly ChunkedStore<BlockRecord> Blocks = new(10);
    internal readonly ChunkedStore<TxRecord> Txs = new(12);

    /// <summary>
    /// Coefficients per transform block, in scan order up to the end of block: each as a varint of its zigzag-coded
    /// value (7 bits a byte, low bits first, at most 4 bytes for |value| &lt; 2^21), a zero as one byte.
    /// </summary>
    internal readonly ChunkedStore<byte> Coeffs = new(16);

    /// <summary>Palette colours (3 x 8) and warp samples, addressed by <see cref="BlockRecord.ExtraStart"/>.</summary>
    internal readonly ChunkedStore<int> Extra = new(12);

    /// <summary>Palette colour maps (luma then chroma, rows of the block's width), from <see cref="BlockRecord.MapStart"/>.</summary>
    internal readonly ChunkedStore<byte> Maps = new(16);

    internal int BlockCount => Blocks.Position;

    internal Av1TileRecords(int miRowStart, int miRowEnd, int miColStart, int miColEnd, int sbSize4)
    {
        MiRowStart = miRowStart;
        MiRowEnd = miRowEnd;
        MiColStart = miColStart;
        MiColEnd = miColEnd;
        SbSize4 = sbSize4;
        SbRows = (miRowEnd - miRowStart + sbSize4 - 1) / sbSize4;
        SbCols = (miColEnd - miColStart + sbSize4 - 1) / sbSize4;
        SbBlockStart = new int[SbRows * SbCols + 1];
    }

    public void Dispose()
    {
        Blocks.Dispose();
        Txs.Dispose();
        Coeffs.Dispose();
        Extra.Dispose();
        Maps.Dispose();
    }
}

/// <summary>
/// An append-only store of fixed-size chunks (2^shift elements each, from the shared pool). <see cref="Reserve"/> hands
/// out a run of consecutive elements inside one chunk (starting a new chunk when the run would not fit) and returns its
/// position; positions of single elements are consecutive. Chunks never move, so a reader on another thread may index
/// any position published to it while the writer appends (the chunk directory it reads is replaced, not changed).
/// </summary>
internal sealed class ChunkedStore<T> : IDisposable
{
    private readonly int _shift;
    private readonly int _mask;
    private T[][] _chunks = new T[4][];
    private int _chunkCount;

    /// <summary>The position the next <see cref="Reserve"/> of a run that fits starts at.</summary>
    internal int Position { get; private set; }

    internal ChunkedStore(int shift)
    {
        _shift = shift;
        _mask = (1 << shift) - 1;
    }

    internal int Reserve(int count)
    {
        if ((uint)count > (uint)(_mask + 1))
            throw new InvalidDataException("AV1 tile record larger than a record chunk.");
        int pos = Position;
        if ((pos & _mask) + count > _mask + 1)
            pos = (pos | _mask) + 1; // the run does not fit what is left of this chunk: start the next
        int last = (pos + count - 1) >> _shift;
        while (_chunkCount <= last)
        {
            if (_chunkCount == _chunks.Length)
            {
                var bigger = new T[_chunks.Length * 2][];
                _chunks.AsSpan().CopyTo(bigger);
                Volatile.Write(ref _chunks, bigger);
            }
            _chunks[_chunkCount++] = ArrayPool<T>.Shared.Rent(_mask + 1);
        }
        Position = pos + count;
        return pos;
    }

    /// <summary>Gives back the unused tail of the last reservation (count elements), so the next one starts there.</summary>
    internal void Unreserve(int count) => Position -= count;

    internal ref T this[int pos] => ref Volatile.Read(ref _chunks)[pos >> _shift][pos & _mask];

    internal Span<T> Slice(int pos, int count) => Volatile.Read(ref _chunks)[pos >> _shift].AsSpan(pos & _mask, count);

    public void Dispose()
    {
        for (int i = 0; i < _chunkCount; i++)
            ArrayPool<T>.Shared.Return(_chunks[i]);
        _chunks = [];
        _chunkCount = 0;
        Position = 0;
    }
}

/// <summary>The block-level state the reconstruction of one coded block reads (§5.11.5 onwards).</summary>
internal struct BlockRecord
{
    internal int MiRow, MiCol, MiSize;
    internal BlockFlags Flags;
    internal byte SegmentId, YMode, UvMode, FilterIntraMode, PaletteSizeY, PaletteSizeUv, TxSize;
    internal sbyte AngleDeltaY, AngleDeltaUv, CflAlphaU, CflAlphaV;
    internal short QIndex;
    internal byte MotionMode, InterIntraMode, WedgeIndex, WedgeSign, CompoundType, MaskType, NumWarpSamples;
    internal int TxStart, ExtraStart, MapStart;
}

[Flags]
internal enum BlockFlags : ushort
{
    None = 0,
    HasChroma = 1 << 0,
    AvailU = 1 << 1,
    AvailL = 1 << 2,
    AvailUChroma = 1 << 3,
    AvailLChroma = 1 << 4,
    Skip = 1 << 5,
    Lossless = 1 << 6,
    IsInter = 1 << 7,
    UseIntrabc = 1 << 8,
    UseFilterIntra = 1 << 9,
    IsInterIntra = 1 << 10,
    WedgeInterIntra = 1 << 11,
}

/// <summary>One transform block that read coefficients: its type, end of block and nonzero coefficients.</summary>
internal struct TxRecord
{
    internal int Eob;
    internal int CoeffStart;
    internal int CoeffCount;
    internal byte TxType;
}

/// <summary>
/// A monotonically increasing count that one thread publishes and others wait on: a short spin, then a real wait,
/// so idle reconstruction workers do not take CPU time (or an SMT sibling's share) from the parse threads.
/// </summary>
internal sealed class Av1Progress
{
    private int _value;
    private int _waiters;

    internal int Value => Volatile.Read(ref _value);

    internal void Publish(int value)
    {
        // A full fence (not a release store), so the waiter count read below cannot pass the value write: a waiter that
        // registered and then saw the old value is always pulsed.
        Interlocked.Exchange(ref _value, value);
        if (Volatile.Read(ref _waiters) != 0)
        {
            lock (this)
                Monitor.PulseAll(this);
        }
    }

    /// <summary>Wakes every waiter (after a failure elsewhere; they re-check the failure flag they wait with).</summary>
    internal void Abort()
    {
        lock (this)
            Monitor.PulseAll(this);
    }

    /// <summary>Waits until the count reaches <paramref name="target"/>; false if <paramref name="failed"/> got set.</summary>
    internal bool WaitFor(int target, ref int failed)
    {
        var spin = new SpinWait();
        for (int i = 0; i < 64; i++)
        {
            if (Volatile.Read(ref _value) >= target) return true;
            if (Volatile.Read(ref failed) != 0) return false;
            spin.SpinOnce(sleep1Threshold: -1); // never Sleep(1): that is a whole timer tick on Windows
        }
        lock (this)
        {
            Interlocked.Increment(ref _waiters);
            try
            {
                while (Volatile.Read(ref _value) < target)
                {
                    if (Volatile.Read(ref failed) != 0) return false;
                    // A timeout as well, so a missed pulse costs a millisecond and never a hang.
                    Monitor.Wait(this, 1);
                }
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref _waiters);
            }
        }
    }
}
