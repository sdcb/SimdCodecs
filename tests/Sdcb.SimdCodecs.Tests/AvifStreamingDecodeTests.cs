using System.Buffers.Binary;
using System.Text;
using ImageMagick;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Abstractions.CodecSupport;
using Sdcb.SimdCodecs.Avif;
using Sdcb.SimdCodecs.Tests.Streaming;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// AVIF streaming row reader (<see cref="AvifImageDecoder.CreateRowReader"/>), streaming <c>ScaleDenominator</c>
/// downscaling, and gigapixel grid (> 268 MP / > <see cref="Array.MaxLength"/>) support.
/// </summary>
public sealed class AvifStreamingDecodeTests
{
    private static int FuzzIterations => int.TryParse(Environment.GetEnvironmentVariable("AVIF_STREAM_FUZZ_ITERATIONS"), out int n) ? n : 200;
    private static int FuzzSeed => int.TryParse(Environment.GetEnvironmentVariable("AVIF_STREAM_FUZZ_SEED"), out int n) ? n : 20260420;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Lazy<(byte[] TileA, byte[] TileB, byte[] Av1C)> SmallTiles = new(() =>
    {
        (byte[] a, byte[] av1C) = EncodeSingleAv1Tile(64, 64, new MagickColor("#d04030"), new MagickColor("#f0c040"));
        (byte[] b, _) = EncodeSingleAv1Tile(64, 64, new MagickColor("#2060c0"), new MagickColor("#40d090"));
        return (a, b, av1C);
    });

    private static readonly Lazy<(byte[] TileA, byte[] TileB, byte[] Av1C)> LargeTiles = new(() =>
    {
        (byte[] a, byte[] av1C) = EncodeSingleAv1Tile(640, 640, new MagickColor("#c85038"), new MagickColor("#c85038"));
        (byte[] b, _) = EncodeSingleAv1Tile(640, 640, new MagickColor("#3878c8"), new MagickColor("#3878c8"));
        return (a, b, av1C);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Synthetic_grid_streams_exact_rows_across_all_feeds_and_formats(bool gridInMdat)
    {
        (byte[] tileA, byte[] tileB, byte[] av1C) = SmallTiles.Value;
        byte[] file = BuildAvifGrid(
            tileWidth: 64, tileHeight: 64,
            rows: 2, cols: 3,
            outputWidth: 185, outputHeight: 121,
            tileA, tileB, av1C,
            gridInMdat: gridInMdat);

        foreach (PixelFormat format in new[] { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Bgra32, PixelFormat.Gray8 })
        {
            StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, file, format,
                expectStreaming: true, feeds: [StreamingAssert.Feed.Whole]);
            StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, file, format,
                expectStreaming: false, feeds: [StreamingAssert.Feed.OneByte, StreamingAssert.Feed.RandomChunks, StreamingAssert.Feed.AsyncOnly]);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Grid_scale_denominator_and_region_match_whole_decode_for_both_decode_and_row_reader(int scaleDenominator)
    {
        (byte[] tileA, byte[] tileB, byte[] av1C) = SmallTiles.Value;
        byte[] file = BuildAvifGrid(
            tileWidth: 64, tileHeight: 64,
            rows: 2, cols: 3,
            outputWidth: 185, outputHeight: 121,
            tileA, tileB, av1C,
            gridInMdat: true);

        using IDecodedImage whole = AvifImageDecoder.Decode(file, cancellationToken: Ct);

        // Full scaled decode must equal DecodeOptions.Apply (BoxDownscaler) on the unscaled decode.
        DecodeOptions scaleOpts = new() { ScaleDenominator = scaleDenominator };
        using IDecodedImage scaled = AvifImageDecoder.Decode(file, scaleOpts, Ct);
        using IDecodedImage expectedScaled = DecodeOptions.Apply(
            RasterImage.Crop(whole, new PixelRect(0, 0, whole.Width, whole.Height)), scaleOpts);
        (scaled.Width, scaled.Height).ShouldBe((expectedScaled.Width, expectedScaled.Height));
        scaled.Pixels.ToArray().ShouldBe(expectedScaled.Pixels.ToArray());

        // Streaming row reader with ScaleDenominator must equal TryDecodeInto byte for byte.
        StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, file, PixelFormat.Rgb24,
            scaleOpts, expectStreaming: true, feeds: [StreamingAssert.Feed.Whole]);
        StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, file, PixelFormat.Bgra32,
            scaleOpts, expectStreaming: true, feeds: [StreamingAssert.Feed.Whole]);

        // Region + ScaleDenominator on both Decode and OpenRowReader.
        PixelRect scaledRegion = new(7, 5, Math.Min(35, scaled.Width - 7), Math.Min(23, scaled.Height - 5));
        DecodeOptions regionOpts = new() { ScaleDenominator = scaleDenominator, Region = scaledRegion };
        StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, file, PixelFormat.Rgba32,
            regionOpts, expectStreaming: true, feeds: [StreamingAssert.Feed.Whole]);
    }

    [Fact]
    public void Rotated_grid_and_single_tile_fall_back_cleanly_with_exact_rows()
    {
        (byte[] tileA, byte[] tileB, byte[] av1C) = SmallTiles.Value;
        byte[] rotated = BuildAvifGrid(
            tileWidth: 64, tileHeight: 64,
            rows: 2, cols: 2,
            outputWidth: 120, outputHeight: 110,
            tileA, tileB, av1C,
            gridInMdat: false,
            irotAngle: 1);

        StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, rotated, PixelFormat.Rgba32,
            expectStreaming: false, feeds: [StreamingAssert.Feed.Whole, StreamingAssert.Feed.RandomChunks]);

        byte[] singleTile = EncodeSingleAvif(48, 32, new MagickColor("#50a0e0"));
        StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, singleTile, PixelFormat.Rgba32,
            expectStreaming: false, feeds: [StreamingAssert.Feed.Whole, StreamingAssert.Feed.RandomChunks]);
    }

    [Fact]
    public void Gigapixel_grid_refuses_full_single_array_decode_and_supports_info_region_scale_and_streaming()
    {
        // 45 × 45 tiles of 640 × 640 = 28,800 × 28,800 = 829.44 MP:
        //   RGB24 = 2.49 GB > Array.MaxLength (2.14 GB)
        //   RGBA32 = 3.32 GB > Array.MaxLength
        // All 2,025 iloc entries share two 640×640 AV1 tile payloads in mdat, so the file is < 100 KB.
        (byte[] tileA, byte[] tileB, byte[] av1C) = LargeTiles.Value;
        const int GridSide = 45;
        const int TileSide = 640;
        const int CanvasSide = GridSide * TileSide; // 28,800
        byte[] file = BuildAvifGrid(
            tileWidth: TileSide, tileHeight: TileSide,
            rows: GridSide, cols: GridSide,
            outputWidth: CanvasSide, outputHeight: CanvasSide,
            tileA, tileB, av1C,
            gridInMdat: true);

        // 1. Metadata / TryReadInfo works on > 268 MP grids.
        AvifImageDecoder.TryReadInfo(file, out ImageInfo info).ShouldBeTrue();
        (info.Width, info.Height).ShouldBe((CanvasSide, CanvasSide));

        // 2. Full 1:1 single-array decode refuses cleanly with guidance (no multi-GB allocation).
        InvalidDataException ex = Should.Throw<InvalidDataException>(() => AvifImageDecoder.Decode(file, cancellationToken: Ct));
        ex.Message.ShouldContain("ScaleDenominator");
        ex.Message.ShouldContain("Region");
        ex.Message.ShouldContain("OpenRowReader");

        Should.Throw<InvalidDataException>(() => AvifDecoder.Decode(file));
        AvifImageDecoder.TryDecode(file, out IDecodedImage? refused, cancellationToken: Ct).ShouldBeFalse();
        refused.ShouldBeNull();

        // 3. Region decode works at arbitrary coordinates inside the gigapixel grid.
        PixelRect midRegion = new(14000, 14000, 320, 240);
        using IDecodedImage regionImg = AvifImageDecoder.Decode(file, new DecodeOptions { Region = midRegion }, Ct);
        (regionImg.Width, regionImg.Height).ShouldBe((320, 240));

        // 4. OpenRowReader streams 1:1 rows from the gigapixel grid and matches Region byte-for-byte.
        PixelRect topBand = new(0, 0, CanvasSide, 64);
        using IDecodedImage topExpected = AvifImageDecoder.Decode(file, new DecodeOptions { Region = topBand }, Ct);
        using (MemoryStream ms = new(file, writable: false))
        using (IImageRowReader reader = ImageCodecs.OpenRowReader(ms, PixelFormat.Rgb24, cancellationToken: Ct))
        {
            reader.IsStreaming.ShouldBeTrue();
            (reader.Width, reader.Height).ShouldBe((CanvasSide, CanvasSide));
            byte[] band = new byte[CanvasSide * 3 * 64];
            int total = 0;
            while (total < 64)
            {
                int n = reader.ReadRows(band.AsSpan(total * CanvasSide * 3), 64 - total, 0, Ct);
                n.ShouldBeGreaterThan(0);
                total += n;
            }
            band.AsSpan().SequenceEqual(topExpected.Pixels).ShouldBeTrue();
        }

        // 5. Full-image ScaleDenominator = 16 streams through BoxDownscaler without allocating a 2.49 GB raster,
        //    and OpenRowReader with ScaleDenominator = 16 matches Decode byte-for-byte.
        DecodeOptions scale16 = new() { ScaleDenominator = 16 };
        using IDecodedImage scaled = AvifImageDecoder.Decode(file, scale16, Ct);
        (scaled.Width, scaled.Height).ShouldBe((CanvasSide / 16, CanvasSide / 16));

        using (MemoryStream ms = new(file, writable: false))
        using (IImageRowReader reader = ImageCodecs.OpenRowReader(ms, PixelFormat.Rgb24, scale16, cancellationToken: Ct))
        {
            reader.IsStreaming.ShouldBeTrue();
            (reader.Width, reader.Height).ShouldBe((scaled.Width, scaled.Height));
            byte[] streamed = new byte[scaled.Width * scaled.Height * 3];
            int rowBytes = scaled.Width * 3;
            int total = 0;
            while (total < scaled.Height)
            {
                int n = reader.ReadRows(streamed.AsSpan(total * rowBytes), Math.Min(64, scaled.Height - total), 0, Ct);
                n.ShouldBeGreaterThan(0);
                total += n;
            }
            streamed.AsSpan().SequenceEqual(scaled.Pixels).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData("container-grid-1500x990-3x2-crop.avif")]
    [InlineData("container-grid-alpha-1024x768-prem.avif")]
    public void Real_grid_fixtures_stream_exact_rows(string fixture)
    {
        byte[] data = AvifTests.ReadFixture(fixture);
        StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, data, PixelFormat.Rgba32,
            expectStreaming: true, feeds: [StreamingAssert.Feed.Whole]);
        StreamingAssert.RowsEqualDecodeInto(AvifImageDecoder.Registration, data, PixelFormat.Rgb24,
            new DecodeOptions { ScaleDenominator = 2 }, expectStreaming: true, feeds: [StreamingAssert.Feed.Whole]);
    }

    [Fact]
    public void Streaming_fuzz_mutations_decode_or_fail_cleanly()
    {
        (byte[] tileA, byte[] tileB, byte[] av1C) = SmallTiles.Value;
        byte[][] seeds =
        [
            BuildAvifGrid(64, 64, 2, 2, 120, 110, tileA, tileB, av1C, gridInMdat: false),
            BuildAvifGrid(64, 64, 2, 2, 120, 110, tileA, tileB, av1C, gridInMdat: true),
        ];

        int iterations = FuzzIterations;
        Random rng = new(FuzzSeed);
        for (int i = 0; i < iterations; i++)
        {
            byte[] seed = seeds[i % seeds.Length];
            byte[] mutant = Mutate(seed, rng);
            StreamingAssert.Feed feed = (i & 1) == 0 ? StreamingAssert.Feed.Whole : StreamingAssert.Feed.RandomChunks;
            DecodeOptions? options = (i % 3) == 0 ? new DecodeOptions { ScaleDenominator = 2 } : null;
            try
            {
                StreamingAssert.ReadAll(mutant, feed,
                    input => AvifImageDecoder.CreateRowReader(input, PixelFormat.Rgba32, options),
                    out _, out _, out _, seed: i + 1);
            }
            catch (InvalidDataException)
            {
                // Expected for malformed mutations.
            }
            catch (Exception ex)
            {
                Assert.Fail($"AVIF_STREAM_FUZZ_SEED={FuzzSeed} #{i} ({feed}): unexpected {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static byte[] Mutate(byte[] seed, Random rng)
    {
        int mode = rng.Next(4);
        if (mode == 0)
            return seed[..rng.Next(0, seed.Length)];

        byte[] copy = (byte[])seed.Clone();
        int edits = rng.Next(1, 5);
        for (int e = 0; e < edits; e++)
        {
            int pos = rng.Next(copy.Length);
            copy[pos] = mode switch
            {
                1 => (byte)(copy[pos] ^ (1 << rng.Next(8))),
                2 => (byte)rng.Next(256),
                _ => rng.Next(2) == 0 ? (byte)0x00 : (byte)0xFF,
            };
        }
        return copy;
    }

    private static byte[] EncodeSingleAvif(int width, int height, MagickColor color)
    {
        using MagickImage img = new(color, (uint)width, (uint)height);
        img.Depth = 8;
        img.Format = MagickFormat.Avif;
        img.Quality = 90;
        return img.ToByteArray();
    }

    private static (byte[] Av1Payload, byte[] Av1C) EncodeSingleAv1Tile(int width, int height, MagickColor top, MagickColor bottom)
    {
        using MagickImage img = new(top, (uint)width, (uint)height);
        if (top != bottom)
        {
            using MagickImage lower = new(bottom, (uint)width, (uint)(height / 2));
            img.Composite(lower, 0, height / 2, CompositeOperator.Copy);
        }
        img.Depth = 8;
        img.Format = MagickFormat.Avif;
        img.Quality = 90;
        byte[] avif = img.ToByteArray();

        AvifContainer parsed = AvifContainer.Parse(avif);
        byte[] payload = AvifDecoder.ResolveItemBytes(avif, parsed.Items, parsed.Primary.Tiles[0]);

        // Extract raw av1C property payload from the generated AVIF.
        byte[] av1C = FindBoxPayload(avif, "av1C")
            ?? throw new InvalidOperationException("MagickImage AVIF output had no av1C box.");
        return (payload, av1C);
    }

    private static byte[]? FindBoxPayload(byte[] data, string fourCc)
    {
        uint target = FourCc(fourCc);
        return Search(data, 0, data.Length, target);

        static byte[]? Search(byte[] buf, int start, int end, uint target)
        {
            int pos = start;
            while (pos + 8 <= end)
            {
                uint size = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos, 4));
                uint type = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos + 4, 4));
                int boxEnd = size == 0 ? end : pos + (int)size;
                if (boxEnd <= pos + 8 || boxEnd > end) break;
                if (type == target)
                    return buf[(pos + 8)..boxEnd];
                if (type == FourCc("meta"))
                {
                    byte[]? inner = Search(buf, pos + 12, boxEnd, target);
                    if (inner is not null) return inner;
                }
                else if (type == FourCc("iprp") || type == FourCc("ipco"))
                {
                    byte[]? inner = Search(buf, pos + 8, boxEnd, target);
                    if (inner is not null) return inner;
                }
                pos = boxEnd;
            }
            return null;
        }
    }

    /// <summary>
    /// Builds a valid ISOBMFF AVIF <c>grid</c> container whose <paramref name="rows"/> × <paramref name="cols"/>
    /// tiles checkerboard between <paramref name="tileA"/> and <paramref name="tileB"/> (reusing only those two
    /// payloads in <c>mdat</c>, so even gigapixel grids stay small and fast to construct).
    /// </summary>
    private static byte[] BuildAvifGrid(
        int tileWidth, int tileHeight,
        int rows, int cols,
        int outputWidth, int outputHeight,
        byte[] tileA, byte[] tileB, byte[] av1C,
        bool gridInMdat,
        int irotAngle = 0)
    {
        int tileCount = rows * cols;
        // Grid descriptor (ISO/IEC 23008-12 §6.6.2.3.2): version=0, flags=1 (32-bit output dims).
        byte[] gridDesc = new byte[12];
        gridDesc[0] = 0; // version
        gridDesc[1] = 1; // flags: 32-bit output width/height
        gridDesc[2] = (byte)(rows - 1);
        gridDesc[3] = (byte)(cols - 1);
        BinaryPrimitives.WriteUInt32BigEndian(gridDesc.AsSpan(4, 4), (uint)outputWidth);
        BinaryPrimitives.WriteUInt32BigEndian(gridDesc.AsSpan(8, 4), (uint)outputHeight);

        // 1. ftyp
        byte[] ftyp = MakeBox("ftyp", [
            .. Encoding.ASCII.GetBytes("avif"),
            0, 0, 0, 0,
            .. Encoding.ASCII.GetBytes("avif"),
            .. Encoding.ASCII.GetBytes("mif1"),
            .. Encoding.ASCII.GetBytes("miaf"),
        ]);

        // 2. hdlr (pict)
        byte[] hdlr = MakeFullBox("hdlr", 0, 0, [
            0, 0, 0, 0,
            .. Encoding.ASCII.GetBytes("pict"),
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0,
        ]);

        // 3. pitm (version 1, 32-bit item_ID = 1)
        byte[] pitmPayload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(pitmPayload, 1);
        byte[] pitm = MakeFullBox("pitm", 1, 0, pitmPayload);

        // 4. iinf (version 1, 32-bit entry_count; item 1 = grid, items 2..tileCount+1 = av01)
        MemoryStream iinfBody = new();
        WriteU32(iinfBody, (uint)(tileCount + 1));
        iinfBody.Write(MakeInfe(1, "grid"));
        for (int i = 0; i < tileCount; i++)
            iinfBody.Write(MakeInfe((uint)(i + 2), "av01"));
        byte[] iinf = MakeFullBox("iinf", 1, 0, iinfBody.ToArray());

        // 5. iref (version 1, 32-bit item IDs): dimg from item 1 -> items 2..tileCount+1
        MemoryStream dimgBody = new();
        WriteU32(dimgBody, 1);
        WriteU16(dimgBody, (ushort)tileCount);
        for (int i = 0; i < tileCount; i++)
            WriteU32(dimgBody, (uint)(i + 2));
        byte[] iref = MakeFullBox("iref", 1, 0, MakeBox("dimg", dimgBody.ToArray()));

        // 6. iprp -> ipco (1: ispe output, 2: ispe tile, 3: av1C, optional 4: irot) + ipma
        byte[] ispeOut = MakeIspe(outputWidth, outputHeight);
        byte[] ispeTile = MakeIspe(tileWidth, tileHeight);
        byte[] av1CBox = MakeBox("av1C", av1C);
        List<byte[]> ipcoChildren = [ispeOut, ispeTile, av1CBox];
        if (irotAngle != 0)
            ipcoChildren.Add(MakeBox("irot", [(byte)(irotAngle & 3)]));
        byte[] ipco = MakeBox("ipco", Concat(ipcoChildren));

        MemoryStream ipmaBody = new();
        WriteU32(ipmaBody, (uint)(tileCount + 1));
        // Item 1 (grid): property 1 (ispeOut) + optional property 4 (irot, essential)
        WriteU32(ipmaBody, 1);
        ipmaBody.WriteByte((byte)(irotAngle != 0 ? 2 : 1));
        ipmaBody.WriteByte(1); // ispeOut
        if (irotAngle != 0)
            ipmaBody.WriteByte(0x80 | 4); // essential irot
        // Items 2..tileCount+1 (av01): properties 2 (ispeTile) and 3 (av1C, essential)
        for (int i = 0; i < tileCount; i++)
        {
            WriteU32(ipmaBody, (uint)(i + 2));
            ipmaBody.WriteByte(2);
            ipmaBody.WriteByte(2);
            ipmaBody.WriteByte(0x80 | 3);
        }
        byte[] ipma = MakeFullBox("ipma", 1, 0, ipmaBody.ToArray());
        byte[] iprp = MakeBox("iprp", Concat([ipco, ipma]));

        // 7. Optional idat (if grid is stored in idat)
        byte[] idat = gridInMdat ? [] : MakeBox("idat", gridDesc);

        // 8. Build mdat payload: [optional gridDesc][tileA][tileB]
        int gridOffsetInMdat = 0;
        int tileAOffsetInMdat = gridInMdat ? gridDesc.Length : 0;
        int tileBOffsetInMdat = tileAOffsetInMdat + tileA.Length;
        byte[] mdatPayload = gridInMdat ? Concat([gridDesc, tileA, tileB]) : Concat([tileA, tileB]);
        byte[] mdat = MakeBox("mdat", mdatPayload);

        // 9. Compute exact mdat data start offset: build iloc with placeholder 0, measure meta, then patch iloc.
        byte[] ilocPlaceholder = BuildIloc(rows, cols, gridInMdat, gridDesc.Length, tileA.Length, tileB.Length,
            mdatDataStart: 0, gridOffsetInMdat, tileAOffsetInMdat, tileBOffsetInMdat);
        byte[] metaPlaceholder = MakeFullBox("meta", 0, 0, Concat([hdlr, pitm, iinf, iref, iprp, ilocPlaceholder, idat]));
        uint mdatDataStart = (uint)(ftyp.Length + metaPlaceholder.Length + 8);

        byte[] iloc = BuildIloc(rows, cols, gridInMdat, gridDesc.Length, tileA.Length, tileB.Length,
            mdatDataStart, gridOffsetInMdat, tileAOffsetInMdat, tileBOffsetInMdat);
        byte[] meta = MakeFullBox("meta", 0, 0, Concat([hdlr, pitm, iinf, iref, iprp, iloc, idat]));
        meta.Length.ShouldBe(metaPlaceholder.Length);

        return Concat([ftyp, meta, mdat]);
    }

    private static byte[] BuildIloc(
        int rows, int cols,
        bool gridInMdat, int gridLen, int tileALen, int tileBLen,
        uint mdatDataStart, int gridOffInMdat, int tileAOffInMdat, int tileBOffInMdat)
    {
        int tileCount = rows * cols;
        MemoryStream body = new();
        // offset_size=4, length_size=4, base_offset_size=0, index_size=0
        body.WriteByte(0x44);
        body.WriteByte(0x00);
        WriteU32(body, (uint)(tileCount + 1)); // version 2: 32-bit item_count

        // Item 1 (grid)
        WriteU32(body, 1);
        WriteU16(body, (ushort)(gridInMdat ? 0 : 1)); // construction_method: 0=file, 1=idat
        WriteU16(body, 0); // data_reference_index
        WriteU16(body, 1); // extent_count
        WriteU32(body, gridInMdat ? mdatDataStart + (uint)gridOffInMdat : 0u);
        WriteU32(body, (uint)gridLen);

        // Items 2..tileCount+1 (av01 checkerboard)
        uint offA = mdatDataStart + (uint)tileAOffInMdat;
        uint offB = mdatDataStart + (uint)tileBOffInMdat;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                bool useA = ((r + c) & 1) == 0;
                WriteU32(body, (uint)(idx + 2));
                WriteU16(body, 0); // construction_method = 0 (file)
                WriteU16(body, 0);
                WriteU16(body, 1);
                WriteU32(body, useA ? offA : offB);
                WriteU32(body, (uint)(useA ? tileALen : tileBLen));
            }
        }
        return MakeFullBox("iloc", 2, 0, body.ToArray());
    }

    private static byte[] MakeInfe(uint itemId, string itemType)
    {
        byte[] payload = new byte[11];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), itemId);
        // protection_index = 0 (bytes 4..6)
        Encoding.ASCII.GetBytes(itemType, payload.AsSpan(6, 4));
        // null-terminated empty item_name (byte 10 = 0)
        return MakeFullBox("infe", 3, 0, payload);
    }

    private static byte[] MakeIspe(int width, int height)
    {
        byte[] payload = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), (uint)height);
        return MakeFullBox("ispe", 0, 0, payload);
    }

    private static byte[] MakeBox(string type, byte[] payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4, 4));
        payload.CopyTo(box, 8);
        return box;
    }

    private static byte[] MakeFullBox(string type, byte version, uint flags, byte[] payload)
    {
        byte[] box = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes(type, box.AsSpan(4, 4));
        box[8] = version;
        box[9] = (byte)(flags >> 16);
        box[10] = (byte)(flags >> 8);
        box[11] = (byte)flags;
        payload.CopyTo(box, 12);
        return box;
    }

    private static uint FourCc(string s) =>
        ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3];

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static byte[] Concat(IReadOnlyList<byte[]> parts)
    {
        int total = 0;
        for (int i = 0; i < parts.Count; i++) total += parts[i].Length;
        byte[] result = new byte[total];
        int offset = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            parts[i].CopyTo(result, offset);
            offset += parts[i].Length;
        }
        return result;
    }
}
