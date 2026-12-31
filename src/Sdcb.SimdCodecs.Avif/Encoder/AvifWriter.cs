using System.Buffers.Binary;
using System.Text;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Avif.Av1;

namespace Sdcb.SimdCodecs.Avif;

/// <summary>One coded AV1 sequence: the samples (one for a still picture) and what describes them.</summary>
internal sealed record AvifStream(Av1SequenceConfig Config, byte[] SequenceObu, IReadOnlyList<byte[]> Samples)
{
    /// <summary>Whether each sample is a key frame.</summary>
    internal required bool[] Sync { get; init; }
}

/// <summary>What goes into the file beside the coded pictures.</summary>
internal sealed record AvifFileInfo
{
    /// <summary>colr nclx codepoints; null to leave the colour to the ICC profile (the matrix is in the AV1 stream).</summary>
    internal (int Primaries, int Transfer, int Matrix)? Nclx { get; init; }
    internal byte[]? Icc { get; init; }
    internal byte[]? Exif { get; init; }
    internal byte[]? Xmp { get; init; }
    internal ImageOrientation Orientation { get; init; } = ImageOrientation.Normal;
    internal AvifContentLight? ContentLight { get; init; }
    internal bool Premultiplied { get; init; }
    /// <summary>The frames' durations in units of 1 / <see cref="Timescale"/> second; null for a still picture.</summary>
    internal uint[]? Durations { get; init; }
    internal uint Timescale { get; init; } = 1000;
    /// <summary>Times the animation plays; 0 for ever.</summary>
    internal int LoopCount { get; init; }
}

/// <summary>
/// Writes AVIF files: the item model of a still picture (ISO/IEC 14496-12 §8.11, 23008-12, AV1 Image File Format v1.1),
/// and for an animation also the image sequence tracks, whose first frames are the still picture's items.
/// </summary>
internal sealed class AvifWriter
{
    private byte[] _buf = new byte[4096];
    private int _length;
    // Places holding an offset into the media data, to be made absolute once it is known where that starts.
    private readonly List<int> _mediaOffsets = [];

    internal static byte[] Write(AvifStream color, AvifStream? alpha, AvifFileInfo info)
    {
        var w = new AvifWriter();
        w.WriteFile(color, alpha, info);
        return w._buf[..w._length];
    }

    private void Reserve(int n)
    {
        if (_length + n > _buf.Length)
            Array.Resize(ref _buf, (int)Math.Min(Array.MaxLength, Math.Max(_buf.Length * 2L, (long)_length + n)));
    }

    private void U8(int v) { Reserve(1); _buf[_length++] = (byte)v; }
    private void U16(int v) { Reserve(2); BinaryPrimitives.WriteUInt16BigEndian(_buf.AsSpan(_length), (ushort)v); _length += 2; }
    private void U32(uint v) { Reserve(4); BinaryPrimitives.WriteUInt32BigEndian(_buf.AsSpan(_length), v); _length += 4; }
    private void U64(ulong v) { U32((uint)(v >> 32)); U32((uint)v); }
    private void Bytes(ReadOnlySpan<byte> v) { Reserve(v.Length); v.CopyTo(_buf.AsSpan(_length)); _length += v.Length; }
    private void Zeros(int n) { for (int i = 0; i < n; i++) U8(0); }

    /// <summary>A box whose size is filled in when the returned scope ends.</summary>
    private Scope Box(ReadOnlySpan<byte> type)
    {
        int start = _length;
        U32(0);
        Bytes(type);
        return new Scope(this, start);
    }

    private Scope FullBox(ReadOnlySpan<byte> type, int version, int flags)
    {
        var scope = Box(type);
        U32((uint)(version << 24 | flags));
        return scope;
    }

    private readonly struct Scope(AvifWriter writer, int start) : IDisposable
    {
        public void Dispose() => BinaryPrimitives.WriteUInt32BigEndian(writer._buf.AsSpan(start), (uint)(writer._length - start));
    }

    private sealed record Item(int Id, string Type, uint Offset, uint Length);

    private void WriteFile(AvifStream color, AvifStream? alpha, AvifFileInfo info)
    {
        bool animated = info.Durations is not null;
        // The media data: the colour samples, the alpha samples, then the metadata items.
        var media = new List<byte[]>(color.Samples);
        uint colorLength = Sum(color.Samples), at = colorLength;
        var items = new List<Item> { new(1, "av01", 0, (uint)color.Samples[0].Length) };
        uint alphaOffset = at;
        if (alpha is not null)
        {
            items.Add(new(2, "av01", at, (uint)alpha.Samples[0].Length));
            media.AddRange(alpha.Samples);
            at += Sum(alpha.Samples);
        }
        if (info.Exif is { Length: > 0 } exif)
        {
            // 23008-12 A.2.1: the offset from here to the TIFF header, which starts right after it.
            media.Add([0, 0, 0, 0, .. exif]);
            items.Add(new(3, "Exif", at, (uint)exif.Length + 4));
            at += (uint)exif.Length + 4;
        }
        if (info.Xmp is { Length: > 0 } xmp)
        {
            media.Add(xmp);
            items.Add(new(4, "mime", at, (uint)xmp.Length));
            at += (uint)xmp.Length;
        }

        using (Box("ftyp"u8))
        {
            Bytes(animated ? "avis"u8 : "avif"u8);
            U32(0);
            Bytes("avif"u8);
            if (animated)
            {
                Bytes("avis"u8);
                Bytes("msf1"u8);
                Bytes("iso8"u8);
            }
            Bytes("mif1"u8);
            Bytes("miaf"u8);
            // The profiles of the AVIF specification: Baseline (Main profile to level 5.1) and Advanced (High to 6.0).
            if (color.Config.Profile == 0 && color.Config.Level <= 13) Bytes("MA1B"u8);
            else if (color.Config.Profile == 1 && color.Config.Level <= 16) Bytes("MA1A"u8);
        }
        WriteMeta(color, alpha, info, items);
        if (animated)
            WriteMovie(color, alpha, info, alphaOffset);

        long total = 8L + at;
        if (_length + total > Array.MaxLength)
            throw new ArgumentException("The encoded file is too large.");
        U32((uint)total);
        Bytes("mdat"u8);
        foreach (int place in _mediaOffsets)
        {
            var span = _buf.AsSpan(place);
            BinaryPrimitives.WriteUInt32BigEndian(span, BinaryPrimitives.ReadUInt32BigEndian(span) + (uint)_length);
        }
        Reserve((int)at);
        foreach (byte[] part in media)
            Bytes(part);
    }

    private static uint Sum(IReadOnlyList<byte[]> samples)
    {
        long sum = 0;
        foreach (byte[] s in samples) sum += s.Length;
        return sum <= int.MaxValue ? (uint)sum : throw new ArgumentException("The encoded file is too large.");
    }

    private void Handler(ReadOnlySpan<byte> type)
    {
        using (FullBox("hdlr"u8, 0, 0))
        {
            U32(0);
            Bytes(type);
            Zeros(12);
            U8(0); // an empty name
        }
    }

    private void WriteMeta(AvifStream color, AvifStream? alpha, AvifFileInfo info, List<Item> items)
    {
        using var meta = FullBox("meta"u8, 0, 0);
        Handler("pict"u8);
        using (FullBox("pitm"u8, 0, 0))
            U16(1);
        using (FullBox("iloc"u8, 0, 0))
        {
            U8(0x44); // 4-byte offsets and lengths
            U8(0);
            U16(items.Count);
            foreach (var item in items)
            {
                U16(item.Id);
                U16(0); // this file
                U16(1); // one extent
                _mediaOffsets.Add(_length);
                U32(item.Offset);
                U32(item.Length);
            }
        }
        using (FullBox("iinf"u8, 0, 0))
        {
            U16(items.Count);
            foreach (var item in items)
            {
                using (FullBox("infe"u8, 2, item.Id >= 3 ? 1 : 0)) // metadata items are hidden
                {
                    U16(item.Id);
                    U16(0);
                    Bytes(Encoding.ASCII.GetBytes(item.Type));
                    Bytes(item.Id switch { 1 => "Color\0"u8, 2 => "Alpha\0"u8, 3 => "Exif\0"u8, _ => "XMP\0"u8 });
                    if (item.Type == "mime")
                        Bytes("application/rdf+xml\0"u8);
                }
            }
        }
        if (items.Count > 1)
        {
            using (FullBox("iref"u8, 0, 0))
            {
                if (alpha is not null)
                {
                    Reference("auxl"u8, 2, 1);
                    if (info.Premultiplied)
                        Reference("prem"u8, 1, 2);
                }
                foreach (var item in items)
                {
                    if (item.Id >= 3)
                        Reference("cdsc"u8, item.Id, 1);
                }
            }
        }

        using (Box("iprp"u8))
        {
            // Property indices count from one in the order written; the high bit of an association marks it essential.
            var colorProperties = new List<int>();
            var alphaProperties = new List<int>();
            int index = 0;
            using (Box("ipco"u8))
            {
                using (FullBox("ispe"u8, 0, 0))
                {
                    U32((uint)color.Config.Width);
                    U32((uint)color.Config.Height);
                }
                colorProperties.Add(++index);
                alphaProperties.Add(index);
                PixelInformation(color.Config);
                colorProperties.Add(++index);
                Configuration(color);
                colorProperties.Add(++index | 0x80);
                if (info.Nclx is not null)
                {
                    ColourCodepoints(info);
                    colorProperties.Add(++index);
                }
                if (info.Icc is { Length: > 0 })
                {
                    ColourProfile(info.Icc);
                    colorProperties.Add(++index);
                }
                if (info.ContentLight is { } light)
                {
                    using (Box("clli"u8))
                    {
                        U16(light.MaxContentLightLevel);
                        U16(light.MaxPictureAverageLightLevel);
                    }
                    colorProperties.Add(++index);
                }
                if (alpha is not null)
                {
                    PixelInformation(alpha.Config);
                    alphaProperties.Add(++index);
                    Configuration(alpha);
                    alphaProperties.Add(++index | 0x80);
                    using (FullBox("auxC"u8, 0, 0))
                        Bytes(Encoding.ASCII.GetBytes(AvifContainer.AlphaUrn + "\0"));
                    alphaProperties.Add(++index);
                }
                // The transforms come last, rotation before mirroring (MIAF §7.3.6.7), and apply to the alpha alike.
                var (angle, axis) = Transforms(info.Orientation);
                if (angle != 0)
                {
                    using (Box("irot"u8))
                        U8(angle);
                    colorProperties.Add(++index | 0x80);
                    alphaProperties.Add(index | 0x80);
                }
                if (axis >= 0)
                {
                    using (Box("imir"u8))
                        U8(axis);
                    colorProperties.Add(++index | 0x80);
                    alphaProperties.Add(index | 0x80);
                }
            }
            using (FullBox("ipma"u8, 0, 0))
            {
                U32(alpha is null ? 1u : 2u);
                Associate(1, colorProperties);
                if (alpha is not null)
                    Associate(2, alphaProperties);
            }
        }

        void Reference(ReadOnlySpan<byte> type, int from, int to)
        {
            using (Box(type))
            {
                U16(from);
                U16(1);
                U16(to);
            }
        }

        void Associate(int item, List<int> properties)
        {
            U16(item);
            U8(properties.Count);
            foreach (int p in properties) U8(p);
        }
    }

    /// <summary>
    /// The irot angle (quarter turns anti-clockwise) and imir axis (0: top and bottom swap, 1: left and right; -1: none)
    /// that show stored pixels as an Exif orientation asks: the rotation is applied first.
    /// </summary>
    internal static (int Angle, int Axis) Transforms(ImageOrientation orientation) => (int)orientation switch
    {
        2 => (0, 1),
        3 => (2, -1),
        4 => (0, 0),
        5 => (1, 0),
        6 => (3, -1),
        7 => (3, 0),
        8 => (1, -1),
        _ => (0, -1),
    };

    private void PixelInformation(Av1SequenceConfig config)
    {
        using (FullBox("pixi"u8, 0, 0))
        {
            int channels = config.Monochrome ? 1 : 3;
            U8(channels);
            for (int i = 0; i < channels; i++) U8(config.BitDepth);
        }
    }

    private void Configuration(AvifStream stream)
    {
        var c = stream.Config;
        using (Box("av1C"u8))
        {
            U8(0x81);
            U8(c.Profile << 5 | c.Level);
            U8((c.BitDepth > 8 ? 0x40 : 0) | (c.BitDepth == 12 ? 0x20 : 0) | (c.Monochrome ? 0x10 : 0) | c.SubX << 3 | c.SubY << 2);
            U8(0);
            Bytes(stream.SequenceObu);
        }
    }

    private void ColourCodepoints(AvifFileInfo info)
    {
        var (primaries, transfer, matrix) = info.Nclx!.Value;
        using (Box("colr"u8))
        {
            Bytes("nclx"u8);
            U16(primaries);
            U16(transfer);
            U16(matrix);
            U8(0x80); // full range
        }
    }

    private void ColourProfile(byte[] icc)
    {
        using (Box("colr"u8))
        {
            Bytes("prof"u8);
            Bytes(icc);
        }
    }

    // ----- Image sequence -----

    private static ReadOnlySpan<byte> UnityMatrix =>
    [
        0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x40, 0, 0, 0,
    ];

    private void WriteMovie(AvifStream color, AvifStream? alpha, AvifFileInfo info, uint alphaOffset)
    {
        ulong once = 0;
        foreach (uint d in info.Durations!) once += d;
        // A track's duration covers its repeats; all ones when they do not end.
        ulong whole = info.LoopCount == 0 ? ulong.MaxValue : once * (ulong)info.LoopCount;
        using (Box("moov"u8))
        {
            using (FullBox("mvhd"u8, 1, 0))
            {
                U64(0); // creation and modification times: unknown
                U64(0);
                U32(info.Timescale);
                U64(whole);
                U32(0x00010000); // rate 1.0
                U16(0x0100);     // volume
                Zeros(10);
                Bytes(UnityMatrix);
                Zeros(24);
                U32(alpha is null ? 2u : 3u); // next_track_ID
            }
            WriteTrack(1, color, info, once, whole, 0, isAlpha: false);
            if (alpha is not null)
                WriteTrack(2, alpha, info, once, whole, alphaOffset, isAlpha: true);
        }
    }

    private void WriteTrack(int id, AvifStream stream, AvifFileInfo info, ulong once, ulong whole, uint offset, bool isAlpha)
    {
        var c = stream.Config;
        using var trak = Box("trak"u8);
        using (FullBox("tkhd"u8, 1, isAlpha ? 1 : 3)) // enabled; the colour track in the movie
        {
            U64(0);
            U64(0);
            U32((uint)id);
            U32(0);
            U64(whole);
            Zeros(16); // reserved, layer, alternate_group, volume
            Bytes(UnityMatrix);
            U32((uint)c.Width << 16);
            U32((uint)c.Height << 16);
        }
        using (Box("edts"u8))
        using (FullBox("elst"u8, 1, info.LoopCount == 1 ? 0 : 1)) // the edit repeats until the track's duration is filled
        {
            U32(1);
            U64(once);
            U64(0);
            U32(0x00010000);
        }
        if (isAlpha)
        {
            using (Box("tref"u8))
            {
                using (Box("auxl"u8))
                    U32(1);
            }
        }
        else if (info.Premultiplied)
        {
            using (Box("tref"u8))
            using (Box("prem"u8))
                U32(2);
        }
        using (Box("mdia"u8))
        {
            using (FullBox("mdhd"u8, 1, 0))
            {
                U64(0);
                U64(0);
                U32(info.Timescale);
                U64(once);
                U16(0x55C4); // undetermined language
                U16(0);
            }
            Handler(isAlpha ? "auxv"u8 : "pict"u8);
            using (Box("minf"u8))
            {
                using (FullBox("vmhd"u8, 0, 1))
                    Zeros(8);
                using (Box("dinf"u8))
                using (FullBox("dref"u8, 0, 0))
                {
                    U32(1);
                    using (FullBox("url "u8, 0, 1)) { } // the media is in this file
                }
                using (Box("stbl"u8))
                    WriteSampleTable(stream, info, offset, isAlpha);
            }
        }
    }

    private void WriteSampleTable(AvifStream stream, AvifFileInfo info, uint offset, bool isAlpha)
    {
        var c = stream.Config;
        using (FullBox("stsd"u8, 0, 0))
        {
            U32(1);
            using (Box("av01"u8))
            {
                Zeros(6);
                U16(1); // data_reference_index
                Zeros(16);
                U16(c.Width);
                U16(c.Height);
                U32(0x00480000); // 72 dpi
                U32(0x00480000);
                U32(0);
                U16(1); // frames per sample
                Zeros(32);
                U16(0x0018);
                U16(0xFFFF);
                Configuration(stream);
                if (!isAlpha)
                {
                    if (info.Nclx is not null) ColourCodepoints(info);
                    if (info.Icc is { Length: > 0 }) ColourProfile(info.Icc);
                }
                using (FullBox("ccst"u8, 0, 0))
                {
                    bool allIntra = Array.TrueForAll(stream.Sync, s => s);
                    U32((allIntra ? 1u << 31 : 0) | 1u << 30 | (allIntra ? 0u : 1u) << 26); // intra prediction used, one reference per picture
                }
                if (isAlpha)
                {
                    using (FullBox("auxi"u8, 0, 0))
                        Bytes(Encoding.ASCII.GetBytes(AvifContainer.AlphaUrn + "\0"));
                }
            }
        }
        using (FullBox("stts"u8, 0, 0))
        {
            var runs = new List<(uint Count, uint Delta)>();
            foreach (uint d in info.Durations!)
            {
                if (runs.Count > 0 && runs[^1].Delta == d) runs[^1] = (runs[^1].Count + 1, d);
                else runs.Add((1, d));
            }
            U32((uint)runs.Count);
            foreach (var (count, delta) in runs)
            {
                U32(count);
                U32(delta);
            }
        }
        using (FullBox("stsc"u8, 0, 0))
        {
            U32(1);
            U32(1);
            U32((uint)stream.Samples.Count);
            U32(1);
        }
        using (FullBox("stsz"u8, 0, 0))
        {
            U32(0);
            U32((uint)stream.Samples.Count);
            foreach (byte[] sample in stream.Samples) U32((uint)sample.Length);
        }
        using (FullBox("stco"u8, 0, 0))
        {
            U32(1);
            _mediaOffsets.Add(_length);
            U32(offset);
        }
        using (FullBox("stss"u8, 0, 0))
        {
            U32((uint)stream.Sync.Count(static s => s));
            for (int i = 0; i < stream.Sync.Length; i++)
            {
                if (stream.Sync[i]) U32((uint)i + 1);
            }
        }
    }
}
