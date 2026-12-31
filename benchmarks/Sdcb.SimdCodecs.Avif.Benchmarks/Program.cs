using System.Text.RegularExpressions;
using BenchmarkDotNet.Running;
using Sdcb.SimdCodecs.Avif.Benchmarks;

const string Usage = """
    Sdcb.SimdCodecs AVIF decode benchmark. Run from the repository root:

      info                         machine CPU / SIMD / libavif codec summary
      verify [--fixtures RE]       verify ours vs libavif[dav1d] before timing
      equivalence [--fixtures RE]  verify serial vs parallel decode produce identical RGBA
      single [--reps N] [--fixtures RE]
                                   single-core (1T) ours vs libavif[dav1d]
      multi [--reps N] [--fixtures RE] [--magick]
                                   multi-core ours vs libavif[dav1d] (+ optional Magick.NET)
      anim [--reps N] [--fixtures RE]
                                   animated AVIF sequence decode (1T & MT), ours vs libavif[dav1d]
      quick [--reps N] [--fixtures RE] [--multi]
                                   fast A/B timing of ours only
      ablate [--reps N] [--fixtures RE] [--anim]
                                   single-core stage-by-stage ablation
      stages [--reps N] [--fixtures RE] [--multi] [--anim]
                                   stage timers inside tile decoding (AVIF_STAGE_TIMERS=1; 1T unless --multi)
      memory [--fixtures RE]       peak memory of one decode, ours vs libavif[dav1d], 1T and MT (a fresh process per cell)
      baseline [git-ref]           build git-ref's (default HEAD) Avif package into .cache/baseline for 'ab'
      ab [--reps N] [--fixtures RE] [--multi] [--anim] [--stage CASE] [--gcstats] [--output-changed]
                                   same-process A/B: the baseline vs the working tree (1T unless --multi;
                                   --anim: every frame of the animated fixtures; --stage -lpf etc.: also time
                                   each side with that ablation case and report the stage's own cost;
                                   --gcstats: each side's gen2 collections per rep, GC pause and page faults;
                                   --output-changed: time outputs that differ on purpose too, marked *)
      encode [--images RE] [--mp N] [--efforts 4,6] [--speeds 6,8] [--sub 420|422|444] [--depth 8|10|12] [--threads N] [--webp] [--lossless | --quality | --anim] [--tune 4:KeepBelow=2,TxDepth=0;...]
                                   encoder BD-rate (or lossless size) and CPU time, ours vs libavif[aom], on the
                                   JPEG benchmark's corpus masters
      [--filter ...] [BDN args]    BenchmarkDotNet (AvifDecodeBenchmarks)
    """;

string command = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : "bdn";
string? Opt(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
int Reps() => int.TryParse(Opt("--reps"), out int r) ? r : 3;

string[] Select(string[] defaults)
{
    string? pattern = Opt("--fixtures");
    if (pattern is null) return defaults;
    return defaults.Where(f => Regex.IsMatch(f, pattern)).ToArray();
}

switch (command)
{
    case "info":
        NativeAvif.SelfCheck();
        Console.WriteLine(BenchRunner.MachineHeader());
        Console.WriteLine($"Fixtures dir: {AvifInputs.ResolveDirectory()}");
        return 0;
    case "verify":
        return BenchRunner.Verify(Select(AvifInputs.StillFixtures));
    case "equivalence":
        return BenchRunner.Equivalence(Select(AvifInputs.StillFixtures));
    case "single":
        Console.WriteLine(BenchRunner.SingleCore(Select(AvifInputs.StillFixtures), Reps()));
        return 0;
    case "multi":
        Console.WriteLine(BenchRunner.MultiCore(Select(AvifInputs.StillFixtures), Reps(), args.Contains("--magick")));
        return 0;
    case "anim":
        Console.WriteLine(BenchRunner.Anim(Select(AvifInputs.AnimFixtures), Reps()));
        return 0;
    case "quick":
        Console.WriteLine(BenchRunner.Quick(Select(AvifInputs.StillFixtures), Reps(), args.Contains("--multi")));
        return 0;
    case "ablate":
    {
        bool anim = args.Contains("--anim");
        Console.WriteLine(BenchRunner.Ablate(Select(anim ? AvifInputs.AnimFixtures : AvifInputs.StillFixtures), Reps(), anim));
        return 0;
    }
    case "stages":
        return BenchRunner.Stages(Select(args.Contains("--anim") ? AvifInputs.AnimFixtures : AvifInputs.StillFixtures), Reps(), args.Contains("--multi"), args.Contains("--anim"));
    case "memory":
        Console.WriteLine(MemoryRunner.Run(Select(AvifInputs.StillFixtures), Select(AvifInputs.AnimFixtures)));
        return 0;
    case "memchild":
        return MemoryRunner.ChildMain(args[1], args[2], int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture), args[4] == "anim");
    case "baseline":
        Baseline.Build(args.Length > 1 && !args[1].StartsWith("--") ? args[1] : "HEAD");
        return 0;
    case "ab":
        return BenchRunner.Ab(Select(args.Contains("--anim") ? AvifInputs.AnimFixtures : AvifInputs.StillFixtures),
            int.TryParse(Opt("--reps"), out int abReps) ? abReps : 7, args.Contains("--multi"), args.Contains("--anim"), Opt("--stage"), args.Contains("--gcstats"),
            args.Contains("--output-changed"));
    case "encode":
    {
        int[] List(string name, int[] otherwise) => Opt(name) is { } text ? [.. text.Split(',').Select(int.Parse)] : otherwise;
        var request = new EncodeBench.Request(Opt("--images"), double.Parse(Opt("--mp") ?? "0.5", System.Globalization.CultureInfo.InvariantCulture),
            List("--efforts", [4]), List("--speeds", [6]),
            Opt("--sub") switch { "444" => Sdcb.SimdCodecs.Avif.AvifSubsampling.Yuv444, "422" => Sdcb.SimdCodecs.Avif.AvifSubsampling.Yuv422, _ => Sdcb.SimdCodecs.Avif.AvifSubsampling.Yuv420 },
            int.Parse(Opt("--depth") ?? "8"), double.Parse(Opt("--lambda") ?? "1", System.Globalization.CultureInfo.InvariantCulture), args.Contains("--webp"),
            Opt("--tune")?.Split(';') ?? [], int.Parse(Opt("--threads") ?? "1"));
        Console.WriteLine(args.Contains("--lossless") ? EncodeBench.RunLossless(request)
            : args.Contains("--quality") ? EncodeBench.RunQuality(request)
            : args.Contains("--anim") ? EncodeBench.RunAnimation(request)
            : EncodeBench.Run(request));
        return 0;
    }
    case "help":
        Console.WriteLine(Usage);
        return 0;
    default:
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
        return 0;
}
