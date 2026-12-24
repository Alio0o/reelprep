using Avalonia.Controls;
using ReelPrep.App.ViewModels;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;
using ReelPrep.Core.Tools;

namespace ReelPrep.Screens;

/// <summary>Loose subtitles: "--loose folder…" prints what would happen to them (reads only); REELPREP_LOOSE=folder takes pictures.</summary>
internal static class LooseMode
{
    public static async Task<int> Print(string[] folders)
    {
        var tools = new ToolSet();
        await tools.RefreshAsync();
        var probe = new PlexCheckTask();
        var total = new Dictionary<string, int>();
        foreach (var folder in folders)
            foreach (var video in Directory.EnumerateFiles(folder).Where(f => Core.Scan.Scanner.VideoExtensions.Contains(Path.GetExtension(f))).Take(3))
            {
                var files = LooseFinder.For(video);
                var info = await probe.ProbeAsync(tools, video, default);
                var plan = LoosePlanner.Make(video, info.DurationSeconds, LooseSubtitle.Read(files), info.Subtitles, LooseSubtitles.Tidy, ["eng"], merging: false);
                Console.WriteLine($"{Path.GetFileName(video)}  {info.DurationSeconds:0}s  inside: {string.Join(",", info.Subtitles.Select(s => s.Codec + "/" + s.Language))}");
                foreach (var c in plan)
                {
                    total[c.Action.ToString()] = total.GetValueOrDefault(c.Action.ToString()) + 1;
                    if (c.Action != LooseAction.Remove || c.Code == "eng") Console.WriteLine($"    {c.Subtitle.Label,-28} {c.Subtitle.Facts?.Lines,5} lines to {c.Subtitle.Facts?.Last,6:0}  sdh {c.Subtitle.Facts?.SdhShare:0.00}  {c.Action}: {c.Why}");
                }
                var other = plan.Where(c => c.Action == LooseAction.Remove && c.Code != "eng").ToList();
                Console.WriteLine($"    {other.Count} in other languages removed; text and name disagree: {string.Join(" ", other.Where(c => c.Subtitle.Name.Code is { } n && c.Subtitle.Facts!.Languages is { Count: > 0 } l && !l.Contains(n)).Select(c => $"{c.Subtitle.Label}={string.Join("/", c.Subtitle.Facts!.Languages)}"))}");
            }
        Console.WriteLine(string.Join(", ", total.Select(t => $"{t.Key} {t.Value}")));
        return 0;
    }

    public static int Pictures(Window window, MainWindowViewModel vm, string folder, string outDir, Action<Window, string, string> save, Action<Task> wait)
    {
        vm.Page = "library";
        wait(vm.Library.UseFolderAsync(folder));
        wait(vm.Library.CheckCommand.ExecuteAsync(null));
        vm.Library.View = "Plex";
        vm.Library.ExpandAllCommand.Execute(null);
        save(window, outDir, "42-loose-library");
        vm.Page = "direct";
        vm.UseFolder(folder);
        vm.OpenSection = "subtitles";
        wait(vm.AnalyzeCommand.ExecuteAsync(null));
        vm.Results!.Filter = ResultFilter.All;
        var first = vm.Results.Files.First();
        first.IsExpanded = true;
        vm.Results.Selected = first;
        save(window, outDir, "40-loose-list");
        vm.Results.Selected = first.Tracks.OfType<LooseRow>().Last();
        vm.OpenSection = null;
        save(window, outDir, "43-loose-rows");
        vm.LooseSubtitleIndex = 2;
        vm.Results.Files.First().IsExpanded = true;
        save(window, outDir, "41-loose-merge-all");
        return 0;
    }
}
