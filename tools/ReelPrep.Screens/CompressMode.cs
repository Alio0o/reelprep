using ReelPrep.Core.Compress;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>
/// Compress from the command line: --compress &lt;file&gt; [small|library|high|ultra|&lt;kbps&gt;] [--cpu] [--fast|--medium|--slow] [--max <kbps>] [--preview] [--to &lt;file&gt; | --replace]
/// Only measures by default. --to writes the compressed film somewhere else and leaves the original alone.
/// </summary>
internal static class CompressMode
{
    public static int Run(string file, string[] args)
    {
        try { return RunAsync(file, args).GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static async Task<int> RunAsync(string file, string[] args)
    {
        var o = new CompressOptions();
        foreach (var s in Enum.GetValues<CompressSpeed>()) if (args.Contains("--" + s, StringComparer.OrdinalIgnoreCase)) o.Speed = s;
        if (Array.IndexOf(args, "--max") is >= 0 and var m) { o.MaxKbps = int.Parse(args[m + 1]); args = [.. args[..m], .. args[(m + 2)..]]; }
        if (args.Contains("--cpu")) o.Encoder = EncoderChoice.Processor;
        var first = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "medium";
        if (int.TryParse(first, out var kbps)) (o.Preset, o.CustomKbps) = (CompressPreset.Custom, kbps);
        else o.Preset = Enum.Parse<CompressPreset>(first, true);
        var tools = new ToolSet();
        await tools.RefreshAsync();
        var enc = await EncoderCheck.DetectAsync(tools);
        Console.WriteLine($"{enc}\n{enc.Describe(o.Encoder)}");
        var c = new Compressor(tools, enc);
        var plan = CompressPlan.Make(await c.ProbeAsync(file, default), o);
        Console.WriteLine($"{plan.Video.Width}x{plan.Video.Height}{(plan.Video.IsHdr ? " HDR" : "")} {plan.SourceVideoKbps:0} kb/s -> {plan.Width}x{plan.Height}");
        foreach (var a in plan.Audio) Console.WriteLine("  audio " + a.Describe());
        foreach (var s in plan.Subtitles) Console.WriteLine("  subtitle " + s.Track.Describe());
        var clock = System.Diagnostics.Stopwatch.StartNew();
        plan = await c.MeasureAsync(plan, o, default);
        Console.WriteLine($"counted: {plan.SourceVideoKbps:0} kb/s, {plan.Duration:0.0} s ({clock.Elapsed.TotalSeconds:0.0} s)");
        int cq = Array.IndexOf(args, "--quality"); // convert at this quality, no test
        if (cq >= 0)
        {
            var q = await c.EncodeAsync(plan, new(double.Parse(args[cq + 1], System.Globalization.CultureInfo.InvariantCulture)), o, null, default);
            Console.WriteLine($"{o.Speed}: {q.Outcome} in {clock.Elapsed.TotalSeconds:0.0} s: {q.Message}");
            return 0;
        }
        var (best, all) = await c.TestAsync(plan, o, (s, p) => Console.WriteLine($"  {clock.Elapsed.TotalSeconds,5:0.0}s {s}"), default);
        foreach (var t in all) Console.WriteLine($"  {t.Setting}: {t.VideoKbps:0} kb/s, score {t.Score:0.00}, worst {t.Low:0.00}{(t == best ? "  <- picked" : "")}");
        Console.WriteLine($"Test took {clock.Elapsed.TotalSeconds:0} s. {plan.Info.Size / 1e9:0.00} GB -> about {plan.EstimateSize(best.VideoKbps) / 1e9:0.00} GB");
        if (args.Contains("--preview"))
        {
            clock.Restart();
            var p = await c.PreviewAsync(plan, best.Setting, o, null, default);
            Console.WriteLine($"Preview in {clock.Elapsed.TotalSeconds:0} s, score {p.Trial.Score:0.00}: {p.CompressedClip}");
        }
        int to = Array.IndexOf(args, "--to");
        if (to >= 0)
        {
            clock.Restart();
            var r = await ProcessRunner.RunAsync(tools.PathOf(ToolId.Ffmpeg), CompressArgs.Full(plan, best.Setting, enc, enc.UsesCard(o.Encoder), args[to + 1]));
            Console.WriteLine($"exit {r.ExitCode} in {clock.Elapsed:h\\:mm\\:ss}, {new FileInfo(args[to + 1]).Length / 1e9:0.00} GB {r.Errors}");
        }
        if (args.Contains("--replace"))
        {
            clock.Restart();
            var r = await c.EncodeAsync(plan, best.Setting, o, null, default);
            Console.WriteLine($"{r.Outcome} in {clock.Elapsed.TotalSeconds:0} s: {r.Message} {r.Output} kept {r.KeptAt}");
        }
        return 0;
    }
}
