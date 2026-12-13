using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Avif;
using Shouldly;

namespace Sdcb.SimdCodecs.Tests;

/// <summary>
/// The AVIF colour stage (chroma upsampling, matrix, range) against libavif's <c>avifImageYUVToRGB</c>
/// (<see cref="AvifRgbOracle"/>), on random planes and on the planes of real fixtures. Neither H.273 nor the AVIF
/// specification fixes the rounding of interpolated chroma, so the outputs agree to one code value, two where the
/// limited-range gain (up to 2.1 for Cb → B) amplifies the rounding of the interpolated chroma sample.
/// Chroma sample position 0 only: libavif interpolates every position as centred.
/// </summary>
public sealed class AvifRgbOracleTests
{
    public static TheoryData<int, int, int, bool> SyntheticCases()
    {
        var data = new TheoryData<int, int, int, bool>();
        foreach (int depth in new[] { 8, 10, 12 })
            foreach (int mc in new[] { 1, 6, 9, 4, 7, 12, 0, 8, 16, 17 })
                foreach (bool full in new[] { true, false })
                    data.Add(depth, mc, full ? 1 : 0, full);
        return data;
    }

    private static int ColourPrimariesFor(int mc) => mc == 12 ? 9 : 1;

    /// <summary>Random planes of odd and even sizes in every subsampling.</summary>
    [Theory]
    [MemberData(nameof(SyntheticCases))]
    public void RandomPlanes_MatchLibavif(int depth, int mc, int seedSalt, bool fullRange)
    {
        AvifRgbOracle.RequireOrSkip();
        var rng = new Random(depth * 1000 + mc * 10 + seedSalt);
        int max = (1 << depth) - 1;
        foreach (var (w, h) in new[] { (37, 23), (16, 8), (1, 1), (2, 3) })
        {
            foreach (var (subX, subY, mono) in new[] { (0, 0, false), (1, 0, false), (1, 1, false), (0, 0, true) })
            {
                if (mc is 0 or 8 or 16 or 17 && (subX | subY) != 0)
                    continue; // RGB carried in GBR / YCgCo planes is 4:4:4; grey (mono) ignores the matrix
                int cw = (w + subX) >> subX, ch = (h + subY) >> subY;
                ushort[] y = Random(rng, w * h, max);
                ushort[]? cb = mono ? null : Random(rng, cw * ch, max);
                ushort[]? cr = mono ? null : Random(rng, cw * ch, max);
                var s = new AvifRgbOracle.Setup(depth, subX, subY, mono, mc, ColourPrimariesFor(mc), fullRange);
                Compare($"d={depth} mc={mc} full={fullRange} {w}x{h} sub={subX}{subY} mono={mono}", w, h, s, y, cb, cr);
            }
        }
    }

    private static ushort[] Random(Random rng, int n, int max)
    {
        var a = new ushort[n];
        for (int i = 0; i < n; i++) a[i] = (ushort)rng.Next(max + 1);
        return a;
    }

    /// <summary>
    /// Both outputs (8-bit, and 16-bit against libavif's 16-bit RGB) of <paramref name="s"/> over the planes, where
    /// libavif implements the matrix; where it does not, ours must still render (H.273 defines it) or refuse with
    /// <see cref="InvalidDataException"/> as the matrices it cannot do.
    /// </summary>
    private static void Compare(string what, int w, int h, AvifRgbOracle.Setup s, ushort[] y, ushort[]? cb, ushort[]? cr)
    {
        foreach (int outDepth in new[] { 8, 16 })
        {
            var (rc, theirs) = AvifRgbOracle.Convert(w, h, s, y, cb, cr, outDepth);
            var output = outDepth == 8 ? AvifRgbOutput.Rgba8 : AvifRgbOutput.Rgba16;
            var setup = new AvifColorSetup(s.BitDepth, s.MatrixCoefficients, s.FullRange, s.ColourPrimaries, 0, false, 8, true);
            byte[] ours;
            try
            {
                ours = AvifPixelOutputTests.RenderRect<ushort, ushort>(y, cb, cr, null, w, h, w, (w + s.SubX) >> s.SubX, w,
                    s.Monochrome, s.SubX, s.SubY, setup, output);
            }
            catch (InvalidDataException) when (rc != AvifRgbOracle.ResultOk)
            {
                continue;
            }
            if (rc != AvifRgbOracle.ResultOk)
                continue; // libavif leaves this matrix out; ours follows H.273 (checked by AvifColorTests)

            int tol = s.FullRange || s.MatrixCoefficients is 0 or 8 or 16 or 17 ? 1 : 2;
            if (outDepth == 8)
                AssertClose(what + " rgb8", ours, theirs!, tol);
            else
                AssertClose(what + " rgb16", MemoryMarshal.Cast<byte, ushort>(ours).ToArray(), MemoryMarshal.Cast<byte, ushort>(theirs).ToArray(),
                    65535 * 12 / (10 * ((1 << s.BitDepth) - 1))); // one code value at the coded depth (rounded chroma), plus a margin
        }
    }

    /// <summary>
    /// Real fixtures, one per kind of colour stage (limited and full range, 4:2:0 / 4:2:2 / 4:4:4 / grey, 8 to 12
    /// bits, odd sizes, a grid whose chroma is interpolated across cells): our decoded planes through libavif against
    /// our decode. Our planes equal dav1d's (the plane goldens), so this compares the colour stage alone. The grid is
    /// premultiplied, so only its opaque pixels (where premultiplying changes nothing) are compared; RGB channels only.
    /// </summary>
    [Theory]
    [InlineData("photo-fuji-1920x1080-p0-8b-420-aom.avif")]
    [InlineData("photo-almsee-1920x1080-p2-8b-422.avif")]
    [InlineData("photo-almsee-1920x1080-p2-12b-420.avif")]
    [InlineData("screen-ui-1920x1080-p1-10b-444-bt709.avif")]
    [InlineData("photo-carter-1440x1680-p0-10b-400-mono.avif")]
    [InlineData("container-tiny-3x7.avif")]
    [InlineData("container-grid-alpha-1024x768-prem.avif")]
    public void Fixture_MatchesLibavif(string fixture)
    {
        AvifRgbOracle.RequireOrSkip();
        byte[] data = AvifTests.ReadFixture(fixture);
        var planes = AvifDecoder.DecodePlanes(data);
        int w = planes.Width, h = planes.Height;
        planes.ChromaSamplePosition.ShouldBe(0, fixture);
        var s = new AvifRgbOracle.Setup(planes.BitDepth, planes.SubsamplingX, planes.SubsamplingY, planes.Monochrome,
            planes.MatrixCoefficients, planes.ColourPrimaries, planes.FullRange);
        int tol = s.FullRange ? 1 : 2;
        bool[]? opaque = null;
        if (planes is { Alpha: { } alpha, IsPremultiplied: true })
        {
            int top = (1 << planes.AlphaBitDepth) - 1;
            opaque = alpha.Select(a => a == top).ToArray();
            opaque.Count(o => o).ShouldBeGreaterThan(w * h / 20, fixture);
        }

        var (rc8, theirs8) = AvifRgbOracle.Convert(w, h, s, planes.Y, planes.Cb, planes.Cr, 8);
        rc8.ShouldBe(AvifRgbOracle.ResultOk, fixture);
        using (var image = AvifDecoder.Decode(data))
        {
            image.Width.ShouldBe(w, fixture);
            AssertRgbClose(fixture + " rgb8", image.Rgba.ToArray(), theirs8!, opaque, tol);
        }
        if (planes.BitDepth > 8)
        {
            var (rc16, theirs16) = AvifRgbOracle.Convert(w, h, s, planes.Y, planes.Cb, planes.Cr, 16);
            rc16.ShouldBe(AvifRgbOracle.ResultOk, fixture);
            var container = AvifContainer.Parse(data);
            var ours16 = new ushort[w * h * 4];
            AvifDecoder.DecodeContainerToRgba16(data, container, ours16, w, h, TestContext.Current.CancellationToken);
            AssertRgbClose(fixture + " rgb16", ours16, MemoryMarshal.Cast<byte, ushort>(theirs16).ToArray(), opaque,
                65535 * 12 / (10 * ((1 << s.BitDepth) - 1)));
        }
    }

    private static void AssertRgbClose<T>(string what, T[] ours, T[] theirs, bool[]? only, int tol) where T : unmanaged, IConvertible
    {
        ours.Length.ShouldBe(theirs.Length, what);
        int worst = 0, at = -1;
        for (int i = 0; i < ours.Length; i++)
        {
            if (i % 4 == 3 || (only is not null && !only[i / 4]))
                continue;
            int d = Math.Abs(ours[i].ToInt32(null) - theirs[i].ToInt32(null));
            if (d > worst) (worst, at) = (d, i);
        }
        worst.ShouldBeLessThanOrEqualTo(tol, at < 0 ? what : $"{what}: sample {at} (pixel {at / 4}, channel {at % 4}) ours={ours[at]} libavif={theirs[at]}");
    }

    internal static void AssertClose<T>(string what, T[] ours, T[] theirs, int tol) where T : unmanaged, IConvertible
    {
        ours.Length.ShouldBe(theirs.Length, what);
        int worst = 0, at = -1;
        for (int i = 0; i < ours.Length; i++)
        {
            int d = Math.Abs(ours[i].ToInt32(null) - theirs[i].ToInt32(null));
            if (d > worst) (worst, at) = (d, i);
        }
        worst.ShouldBeLessThanOrEqualTo(tol, at < 0 ? what : $"{what}: sample {at} (pixel {at / 4}, channel {at % 4}) ours={ours[at]} libavif={theirs[at]}");
    }
}
