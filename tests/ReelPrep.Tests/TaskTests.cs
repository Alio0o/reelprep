using ReelPrep.Core;
using ReelPrep.Core.Media;
using ReelPrep.Core.Run;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Tests;

[Collection("media")]
public sealed class TaskTests(MediaFixture media)
{
    private readonly LightCleanerTask _cleaner = new();
    private readonly AudioConverterTask _audio = new();

    // Without the tools there is nothing to test against: fail, unless told to skip (REELPREP_SKIP_MEDIA_TESTS=1).
    private bool NoTools() => media.Missing != null && (Environment.GetEnvironmentVariable("REELPREP_SKIP_MEDIA_TESTS") == "1"
        ? true : throw new InvalidOperationException("Tools not found: " + media.Missing));

    private async Task<AnalyzeResult> Analyze(string root, IMediaTask task, object options) =>
        await Analyzer.AnalyzeAsync(root, task, options, media.Tools);

    private static FilePlan Plan(AnalyzeResult r, string name) =>
        r.Plans.Single(p => Path.GetFileName(p.Path) == name);

    [Fact]
    public async Task Cleaner_plans_each_case()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var r = await Analyze(root, _cleaner, new CleanerOptions());

        Assert.DoesNotContain(r.Plans, p => p.Path.Contains("Processed_LightCleaned"));
        Assert.Contains(r.Scan.OldScriptFolders, f => f.EndsWith("Processed_LightCleaned"));

        var multi = Plan(r, "Multi Language (2020).mkv");
        Assert.Equal(FileAction.Rewrite, multi.Action);
        var audio = multi.Tracks.Where(t => t.Track.Type == TrackType.Audio).ToList();
        Assert.Equal([TrackAction.Keep, TrackAction.Drop, TrackAction.Drop], audio.Select(a => a.Action));
        Assert.Contains("Bengali", audio[2].Why); // the old script took "Bengali" for English
        var subs = multi.Tracks.Where(t => t.Track.Type == TrackType.Subtitle).ToList();
        Assert.Equal([TrackAction.Keep, TrackAction.Keep, TrackAction.Drop, TrackAction.Keep], subs.Select(s => s.Action));
        Assert.Equal("English Subtitles (Forced)", subs[1].NewName);
        Assert.Equal("Multi Language (2020)", multi.NewTitle);
        Assert.True(multi.RemoveTags);

        var none = Plan(r, "No English (2019).mkv");
        Assert.Equal(FileAction.Rewrite, none.Action);
        Assert.All(none.Tracks.Where(t => t.Track.Type == TrackType.Audio), t => Assert.Equal(TrackAction.Keep, t.Action));
        Assert.All(none.Tracks.Where(t => t.Track.Type == TrackType.Subtitle), t => Assert.Equal(TrackAction.Drop, t.Action));

        Assert.Equal(FileAction.InPlace, Plan(r, "Labels Only (2021).mkv").Action);
        Assert.Equal(FileAction.NoChange, Plan(r, "Already Clean (2018).mkv").Action);
        var mp4 = Plan(r, "Phone Clip (2022).mp4");
        Assert.Equal(FileAction.Rewrite, mp4.Action);
        Assert.Equal(mp4.Path, mp4.OutputPath); // stays MP4: only the Spanish audio goes
        Assert.All(mp4.Tracks, t => Assert.Null(t.NewName));
        Assert.Equal(FileAction.Rewrite, Plan(r, "Old Rip (2005).avi").Action);
        Assert.Equal(FileAction.NotHandled, Plan(r, "Windows Media (2004).wmv").Action);
        Assert.Equal(FileAction.Rewrite, Plan(r, "Clash (2020).mp4").Action); // an MKV beside it doesn't matter any more
        Assert.Equal(FileAction.InPlace, Plan(r, "Clash (2020).mkv").Action);

        var traps = Plan(r, "Name Traps (2015).mkv");
        var ta = traps.Tracks.Where(t => t.Track.Type == TrackType.Audio).ToList();
        Assert.Equal(TrackAction.Keep, ta[0].Action);   // "English Stereo", tagged und
        Assert.Equal(TrackAction.Drop, ta[1].Action);   // "Paramount Presents" isn't Arabic, and isn't English
    }

    [Fact]
    public async Task Cleaner_run_replaces_verifies_and_keeps_originals()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var options = new CleanerOptions();
        var r = await Analyze(root, _cleaner, options);
        var settings = new RunSettings { KeepOriginals = true, ReadThrough = ReadThroughMode.Always };
        var runner = new Runner(_cleaner, options, media.Tools, root, settings, null);
        var readOnly = Path.Join(root, "Surround", "Read Only (2016).mkv");
        var labelsBefore = File.GetLastWriteTimeUtc(Path.Join(root, "Labels Only (2021).mkv"));

        var results = new Dictionary<string, FileResult>();
        foreach (var plan in r.Plans) results[Path.GetFileName(plan.Path)] = await runner.RunFileAsync(plan, CancellationToken.None);

        Assert.All(results.Where(kv => r.Plans.Single(p => Path.GetFileName(p.Path) == kv.Key).ChangesSomething),
            kv => Assert.True(kv.Value.Ok, kv.Key + ": " + kv.Value.Message));
        Assert.Equal(FileOutcome.Edited, results["Labels Only (2021).mkv"].Outcome);
        Assert.Equal(FileOutcome.Replaced, results["Multi Language (2020).mkv"].Outcome);
        Assert.Equal(labelsBefore, File.GetLastWriteTimeUtc(Path.Join(root, "Labels Only (2021).mkv")));
        Assert.True(File.GetAttributes(readOnly).HasFlag(FileAttributes.ReadOnly));

        // The MP4 stayed an MP4, without the Spanish audio; its original is in the kept originals.
        Assert.False(File.Exists(Path.Join(root, "Phone Clip (2022).mkv")));
        var clip = await _cleaner.ProbeAsync(media.Tools, Path.Join(root, "Phone Clip (2022).mp4"), CancellationToken.None);
        Assert.True(clip.IsMp4);
        Assert.Equal(["eng"], clip.Audio.Select(a => a.Language));
        Assert.Single(clip.Subtitles);
        Assert.Equal(FileAction.NoChange, _cleaner.Plan(clip, options).Action); // nothing left to do
        var kept = Originals.List(root);
        Assert.Contains(kept, k => k.Name == "Phone Clip (2022).mp4");
        Assert.Contains(kept, k => k.Name == "Multi Language (2020).mkv");
        Assert.DoesNotContain(kept, k => k.Name == "Labels Only (2021).mkv"); // edited in place: nothing to keep
        Assert.True(File.Exists(Path.Join(root, ".reelprep", ".plexignore")));
        Assert.Empty(Directory.EnumerateFiles(root, "*" + Paths.PartialSuffix, SearchOption.AllDirectories));

        // Analyzing again: nothing left to do.
        ProbeCache.Enabled = false;
        try
        {
            var again = await Analyze(root, _cleaner, options);
            Assert.All(again.Plans.Where(p => p.Action != FileAction.NotHandled), p => Assert.True(p.Action == FileAction.NoChange, $"{p.Path}: {p.Why}"));
        }
        finally { ProbeCache.Enabled = true; }

        // Fonts survived the rewrite.
        var after = await MkvMergeProbe.ProbeAsync(media.Tools.PathOf(Core.Tools.ToolId.Mkvmerge), Path.Join(root, "Multi Language (2020).mkv"));
        Assert.Equal(1, after.Attachments);
        Assert.Equal(["Video", "Audio", "English Subtitles", "English Subtitles (Forced)", "English Subtitles"], after.Tracks.Select(t => t.Name ?? ""));

        Assert.Equal(kept.Count, Originals.Delete(root));
        Assert.Empty(Originals.List(root));
    }

    [Fact]
    public async Task Originals_are_deleted_when_not_kept_and_restorable_when_kept()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var options = new CleanerOptions();
        var r = await Analyze(root, _cleaner, options);
        var plan = Plan(r, "No English (2019).mkv");
        var result = await new Runner(_cleaner, options, media.Tools, root, new RunSettings { KeepOriginals = false, ReadThrough = ReadThroughMode.Off }, null)
            .RunFileAsync(plan, CancellationToken.None);
        Assert.Equal(FileOutcome.Replaced, result.Outcome);
        Assert.Empty(Originals.List(root));
        Assert.Empty(Directory.EnumerateFiles(root, "*" + Paths.OldSuffix, SearchOption.AllDirectories));

        var plan2 = Plan(r, "Multi Language (2020).mkv");
        long before = new FileInfo(plan2.Path).Length;
        var r2 = await new Runner(_cleaner, options, media.Tools, root, new RunSettings { KeepOriginals = true }, null).RunFileAsync(plan2, CancellationToken.None);
        Assert.True(r2.Ok, r2.Message);
        var kept = Assert.Single(Originals.List(root));
        Originals.Restore(kept, DateTime.Now);
        Assert.Equal(before, new FileInfo(plan2.Path).Length);
        Assert.Single(Originals.List(root)); // the cleaned file took the original's place in the kept folder
    }

    [Fact]
    public async Task User_choices_change_the_plan()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var r = await Analyze(root, _cleaner, new CleanerOptions());
        var multi = Plan(r, "Multi Language (2020).mkv");
        var jpn = multi.Tracks.First(t => t.Track.Language == "jpn" && t.Track.Type == TrackType.Audio);
        var replanned = _cleaner.Plan(multi.Info!, new CleanerOptions(), new Dictionary<int, TrackAction> { [jpn.Track.Id] = TrackAction.Keep });
        var audio = replanned.Tracks.Where(t => t.Track.Type == TrackType.Audio && t.Kept).ToList();
        Assert.Equal(["English", "Japanese"], audio.Select(a => a.NewName ?? a.Track.Name));
        Assert.True(audio[1].UserSet);

        // Keeping the only tracks that would be removed leaves a header-only edit.
        var traps = Plan(r, "Name Traps (2015).mkv");
        var paramount = traps.Tracks.First(t => t.Action == TrackAction.Drop);
        Assert.Equal(FileAction.InPlace, _cleaner.Plan(traps.Info!, new CleanerOptions(), new Dictionary<int, TrackAction> { [paramount.Track.Id] = TrackAction.Keep }).Action);
    }

    /// <summary>7.1 stays 7.1, with every speaker where it was and as loud as it was.</summary>
    [Fact]
    public async Task Seven_one_sound_keeps_every_speaker()
    {
        if (NoTools()) return;
        var root = Directory.CreateDirectory(Path.Join(media.Copy(), "seven")).FullName;
        var film = Path.Join(root, "Seven (2020).mkv");
        var ffmpeg = media.Tools.PathOf(Core.Tools.ToolId.Ffmpeg);
        string gains = string.Join("|", Enumerable.Range(0, 8).Select(i => $"c{i}={Math.Pow(10, -3 * i / 20.0).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}*c0"));
        var made = await Core.Tools.ProcessRunner.RunAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=6", "-f", "lavfi", "-i", $"sine=440:d=6,pan=7.1|{gains}",
            "-map", "0:v", "-map", "1:a", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "flac", "-metadata:s:a", "language=eng", film]);
        Assert.True(made.Ok, made.Errors);
        async Task<List<double>> Loudness()
        {
            var r = await Core.Tools.ProcessRunner.RunAsync(ffmpeg, ["-hide_banner", "-nostdin", "-i", film, "-map", "0:a", "-af", "astats=measure_overall=none:measure_perchannel=RMS_level", "-f", "null", "-"]);
            return [.. r.Errors.Split('\n').Where(l => l.Contains("RMS level")).Select(l => double.Parse(l.Split(' ')[^1].Trim().Replace("-inf", "-999"), System.Globalization.CultureInfo.InvariantCulture))];
        }
        var before = await Loudness();
        var options = new AudioOptions();
        var plan = Assert.Single((await Analyze(root, _audio, options)).Plans);
        var runner = new Runner(_audio, options, media.Tools, root, new RunSettings { ReadThrough = ReadThroughMode.Always }, null);
        var result = await runner.RunFileAsync(plan, CancellationToken.None);
        Assert.True(result.Ok, result.Message);
        var track = Assert.Single((await FfprobeProbe.ProbeAsync(media.Tools.PathOf(Core.Tools.ToolId.Ffprobe), film)).Audio);
        Assert.Equal(("aac", 8), (track.Codec, track.Channels));
        var after = await Loudness();
        Assert.Equal(8, after.Count);
        // The fourth is the bass speaker, which AAC cuts above the lowest tones: 440 Hz isn't there.
        Assert.All(before.Zip(after).Where((_, i) => i != 3), p => Assert.InRange(p.Second - p.First, -1, 1));
    }

    [Fact]
    public async Task Audio_converter_converts_only_what_needs_it()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var options = new AudioOptions();
        var r = await Analyze(root, _audio, options);
        Assert.Equal(FileAction.NotHandled, Plan(r, "Old Rip (2005).avi").Action);

        var mix = Plan(r, "Surround Mix (2017).mkv");
        Assert.Equal(FileAction.Rewrite, mix.Action);
        var a = mix.Tracks.Where(t => t.Track.Type == TrackType.Audio).ToList();
        Assert.Equal([TrackAction.Convert, TrackAction.Keep, TrackAction.Keep, TrackAction.Convert], a.Select(t => t.Action));
        Assert.Equal(("aac", 448, 8), (a[0].TargetCodec, a[0].TargetKbps, a[0].TargetChannels));
        Assert.Equal("", a[0].NewName);   // "FLAC 7.1" would be wrong afterwards
        Assert.Null(a[2].NewName);        // "Commentary" stays

        var traps = Plan(r, "Name Traps (2015).mkv");
        Assert.Equal([TrackAction.Keep, TrackAction.Keep], traps.Tracks.Where(t => t.Track.Type == TrackType.Audio).Select(t => t.Action)); // AC3 stereo plays in Plex: kept

        var runner = new Runner(_audio, options, media.Tools, root, new RunSettings { ReadThrough = ReadThroughMode.Always }, null);
        foreach (var plan in r.Plans.Where(p => p.ChangesSomething))
        {
            var result = await runner.RunFileAsync(plan, CancellationToken.None);
            Assert.True(result.Ok, Path.GetFileName(plan.Path) + ": " + result.Message);
        }
        var after = await FfprobeProbe.ProbeAsync(media.Tools.PathOf(Core.Tools.ToolId.Ffprobe), mix.Path);
        Assert.Equal(["aac", "ac3", "aac", "ac3"], after.Audio.Select(t => t.Codec));
        Assert.Equal([8, 6, 2, 6], after.Audio.Select(t => t.Channels));

        ProbeCache.Enabled = false;
        try
        {
            var again = await Analyze(root, _audio, options);
            Assert.All(again.Plans.Where(p => p.Action != FileAction.NotHandled), p => Assert.Equal(FileAction.NoChange, p.Action));
        }
        finally { ProbeCache.Enabled = true; }
    }

    /// <summary>Seen on a real NAS season: cleaner first, then the audio converter. ffmpeg used to add ENCODER and
    /// DURATION tags, so the cleaner then wanted to edit every converted file again.</summary>
    [Fact]
    public async Task Converting_audio_after_cleaning_leaves_nothing_to_clean()
    {
        if (NoTools()) return;
        var root = media.Copy();
        ProbeCache.Enabled = false;
        try
        {
            var cleanerOptions = new CleanerOptions();
            var cleaned = await Analyze(root, _cleaner, cleanerOptions);
            var cleanRunner = new Runner(_cleaner, cleanerOptions, media.Tools, root, new RunSettings { ReadThrough = ReadThroughMode.Off }, null);
            foreach (var plan in cleaned.Plans.Where(p => p.ChangesSomething))
                Assert.True((await cleanRunner.RunFileAsync(plan, CancellationToken.None)).Ok, plan.Path);

            var audioOptions = new AudioOptions();
            var audio = await Analyze(root, _audio, audioOptions);
            var converted = audio.Plans.Where(p => p.ChangesSomething && p.Info!.IsMatroska).ToList();
            Assert.NotEmpty(converted);
            var audioRunner = new Runner(_audio, audioOptions, media.Tools, root, new RunSettings { ReadThrough = ReadThroughMode.Off }, null);
            foreach (var plan in converted)
                Assert.True((await audioRunner.RunFileAsync(plan, CancellationToken.None)).Ok, plan.Path);

            var again = await Analyze(root, _cleaner, cleanerOptions);
            foreach (var plan in converted)
            {
                var p = again.Plans.Single(x => x.Path == plan.OutputPath);
                Assert.True(p.Action == FileAction.NoChange, $"{Path.GetFileName(p.Path)}: {p.Why}");
            }
        }
        finally { ProbeCache.Enabled = true; }
    }

    /// <summary>The app showed "Writing 0%" for whole files on the NAS.</summary>
    [Fact]
    public async Task Rewrites_report_progress_while_writing()
    {
        if (NoTools()) return;
        var root = media.Copy();
        foreach (var (task, options, name) in new (IMediaTask, object, string)[]
                 {
                     (_audio, new AudioOptions(), "Surround Mix (2017).mkv"),
                     (_cleaner, new CleanerOptions(), "Multi Language (2020).mkv"),
                 })
        {
            var plan = Plan(await Analyze(root, task, options), name);
            var seen = new List<double>();
            var runner = new Runner(task, options, media.Tools, root, new RunSettings { ReadThrough = ReadThroughMode.Off }, null);
            runner.Progress += (_, stage, pct) => { if (stage == "Writing") lock (seen) seen.Add(pct); };
            Assert.True((await runner.RunFileAsync(plan, CancellationToken.None)).Ok);
            Assert.True(seen.Any(p => p > 0 && p < 100), $"{task.Name}: writing progress seen: {string.Join(", ", seen.Distinct())}");
        }
    }

    [Fact]
    public async Task A_failing_tool_leaves_the_original_alone()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var options = new CleanerOptions();
        var r = await Analyze(root, _cleaner, options);
        var plan = Plan(r, "Multi Language (2020).mkv");
        var bytes = await File.ReadAllBytesAsync(plan.Path);

        var broken = new Core.Tools.ToolSet();
        broken.Set(Core.Tools.ToolId.Mkvmerge, Path.Join(root, "missing", "mkvmerge.exe"));
        var result = await new Runner(_cleaner, options, broken, root, new RunSettings(), null).RunFileAsync(plan, CancellationToken.None);
        Assert.Equal(FileOutcome.Failed, result.Outcome);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(plan.Path));
        Assert.Empty(Directory.EnumerateFiles(root, "*" + Paths.PartialSuffix, SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Stopping_mid_file_deletes_the_partial()
    {
        if (NoTools()) return;
        var root = media.Copy();
        var options = new AudioOptions();
        var r = await Analyze(root, _audio, options);
        var plan = Plan(r, "Surround Mix (2017).mkv");
        using var cts = new CancellationTokenSource();
        var runner = new Runner(_audio, options, media.Tools, root, new RunSettings(), null);
        runner.Progress += (_, stage, _) => { if (stage == "Writing") cts.Cancel(); };
        var result = await runner.RunFileAsync(plan, cts.Token);
        Assert.Equal(FileOutcome.Stopped, result.Outcome);
        Assert.True(File.Exists(plan.Path));
        Assert.Empty(Directory.EnumerateFiles(root, "*" + Paths.PartialSuffix, SearchOption.AllDirectories));
    }
}

[Collection("media")]
public sealed class LanguageChoiceTests(MediaFixture media)
{
    private readonly LightCleanerTask _cleaner = new();

    [Fact]
    public async Task Several_audio_and_subtitle_languages_can_be_kept()
    {
        if (media.Missing != null) return;
        var root = media.Copy();
        var options = new CleanerOptions { AudioLanguages = ["eng", "ben"], SubtitleLanguages = ["eng", "fre"] };
        var r = await Analyzer.AnalyzeAsync(root, _cleaner, options, media.Tools);
        var plan = r.Plans.Single(p => Path.GetFileName(p.Path) == "Multi Language (2020).mkv");

        var audio = plan.Tracks.Where(t => t.Track.Type == TrackType.Audio).ToList();
        Assert.Equal([TrackAction.Keep, TrackAction.Drop, TrackAction.Keep], audio.Select(a => a.Action));
        Assert.Contains("only English or Bengali audio is kept", audio[1].Why);
        Assert.Equal(["English", "Bengali"], audio.Where(a => a.Kept).Select(a => a.NewName ?? a.Track.Name));
        var subs = plan.Tracks.Where(t => t.Track.Type == TrackType.Subtitle).ToList();
        Assert.All(subs, s => Assert.Equal(TrackAction.Keep, s.Action));
        Assert.Equal("French Subtitles", subs[2].NewName);

        // Carried out: the new file has exactly those tracks, with those names.
        var result = await new Runner(_cleaner, options, media.Tools, root, new RunSettings(), null).RunFileAsync(plan, CancellationToken.None);
        Assert.True(result.Ok, result.Message);
        var after = await _cleaner.ProbeAsync(media.Tools, result.Output, CancellationToken.None);
        Assert.Equal(["eng", "ben"], after.Audio.Select(a => a.Language));
        Assert.Equal(["English", "Bengali"], after.Audio.Select(a => a.Name ?? ""));
        Assert.Equal(4, after.Subtitles.Count());

        // Nothing left to do with the same choices.
        var again = await Analyzer.AnalyzeAsync(root, _cleaner, options, media.Tools);
        Assert.Equal(FileAction.NoChange, again.Plans.Single(p => Path.GetFileName(p.Path) == "Multi Language (2020).mkv").Action);
    }

    [Fact]
    public void Settings_from_before_keep_their_language_for_audio_and_subtitles()
    {
        var o = System.Text.Json.JsonSerializer.Deserialize<CleanerOptions>("""{"Language":"hin","KeepOriginalAudio":true}""")!;
        Assert.Equal(["hin"], o.AudioLanguages);
        Assert.Equal(["hin"], o.SubtitleLanguages);
        Assert.True(o.KeepOriginalAudio);
        var json = System.Text.Json.JsonSerializer.Serialize(o);
        Assert.DoesNotContain("\"Language\"", json);
        var copy = o.Clone();
        copy.AudioLanguages.Add("eng");
        Assert.Equal(["hin"], o.AudioLanguages);
    }

    [Fact]
    public void A_task_can_take_along_the_tasks_that_run_after_it()
    {
        Assert.Equal(["light-cleaner"], TaskCatalog.AddOnsFor(new AudioConverterTask()).Select(t => t.Id));
        Assert.Empty(TaskCatalog.AddOnsFor(new LightCleanerTask()));
        Assert.Equal("English, Hindi or Tamil", Core.Media.Language.Labels(["eng", "hin", "tam"]));
        Assert.Equal("English", Core.Media.Language.Choices[0].Label);
    }
}
