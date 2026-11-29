namespace Sdcb.SimdCodecs.Avif.Av1;

/// <summary>
/// Frame-sized buffers a multi-frame session reuses. A picture's planes (and the motion field and segment map saved
/// with it) come back when no reference slot and no displayed output holds the picture any more; the post filters'
/// intermediate planes and a frame's block metadata come back as soon as the frame is done. Frames of one sequence
/// share their sizes, so the next frame takes an exact-size buffer from here rather than a fresh large-object
/// allocation the GC would reclaim only much later.
/// </summary>
internal sealed class Av1PlanePool
{
    // A frame in flight holds at most eight reference pictures, the displayed one, the frame being decoded and its
    // post-filter planes, plus one frame's metadata arrays; more free buffers than this are never all needed at once.
    private const int MaxFree = 160;

    private readonly List<Array> _free = [];
    private readonly Lock _lock = new();

    internal T[] Rent<T>(int length, bool clear) where T : unmanaged
    {
        if (length == 0)
            return [];
        T[]? found = null;
        lock (_lock)
        {
            for (int i = _free.Count - 1; i >= 0; i--)
            {
                if (_free[i] is T[] a && a.Length == length)
                {
                    found = a;
                    _free.RemoveAt(i);
                    break;
                }
            }
        }
        if (found is null)
            return clear ? new T[length] : GC.AllocateUninitializedArray<T>(length);
        if (clear)
            Array.Clear(found);
        return found;
    }

    internal void Return(Array? array)
    {
        if (array is null || array.Length == 0)
            return;
        lock (_lock)
        {
            if (_free.Count == MaxFree)
                _free.RemoveAt(0); // the oldest: likely a frame size the sequence has left behind
            _free.Add(array);
        }
    }

    /// <summary>Takes back every plane of <paramref name="planes"/> (byte[][] or ushort[][]) and empties the slots.</summary>
    internal void ReturnPlanes(Array planes)
    {
        if (planes is byte[][] b)
            ReturnPlanes(b);
        else
            ReturnPlanes((ushort[][])planes);
    }

    private void ReturnPlanes<T>(T[][] planes)
    {
        for (int p = 0; p < planes.Length; p++)
        {
            Return(planes[p]);
            planes[p] = [];
        }
    }
}
