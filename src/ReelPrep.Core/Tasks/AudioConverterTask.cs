using System.Text.RegularExpressions;
using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Tasks;

public enum AudioMode { SmartPlex, AacStereo, Ac3Surround, CustomAac, CustomAc3 }

public sealed class AudioOptions
{
    public AudioMode Mode { get; set; } = AudioMode.SmartPlex;
    public int AacKbps { get; set; } = 256;
    public bool ForceStereo { get; set; } = true;
    public int Ac3Kbps { get; set; } = 640;
    /// <summary>Copy tracks that are already in the target format instead of encoding them again.</summary>
    public bool SkipCompatible { get; set; } = true;

    public AudioOptions Clone() => (AudioOptions)MemberwiseClone();

    public string ModeName => Mode switch
    {
        AudioMode.SmartPlex => "Smart Plex (AAC, AC3, E-AC3 and MP3 kept; the rest: stereo → AAC 256k, 5.1 → AC3 640k, 7.1 → AAC 448k 7.1)",
        AudioMode.AacStereo => "Universal AAC stereo 256k",
        AudioMode.Ac3Surround => "AC3 surround 640k",
        AudioMode.CustomAac => $"Custom AAC {Math.Clamp(AacKbps, 32, 1536)}k{(ForceStereo ? " stereo" : "")}",
        _ => $"Custom AC3 {Math.Clamp(Ac3Kbps, 32, 640)}k",
    };
}

/// <summary>
/// The audio converter (from _Audio_Converter_AC3.ps1): converts audio tracks only; video, subtitles, chapters and
/// attachments are copied. Tracks already in the target format are copied, not encoded again, and a file with nothing
/// to convert is left alone. Every result is checked with ffprobe (stream counts, codecs, channels, length).
/// </summary>
public sealed partial class AudioConverterTask : IMediaTask
{
    public string Id => "audio-converter";
    public string Name => "Audio converter";
    public string Description => "Converts audio to Plex-friendly AAC or AC3. Video, subtitles, chapters and fonts are copied untouched.";
    public IReadOnlyList<ToolId> AnalyzeTools => [ToolId.Ffprobe];
    public IReadOnlyList<ToolId> RunTools => [ToolId.Ffmpeg, ToolId.Ffprobe];

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".m4v" };

    public bool Handles(string extension) => Extensions.Contains(extension);

    public Task<MediaInfo> ProbeAsync(ToolSet tools, string path, CancellationToken ct) =>
        FfprobeProbe.ProbeAsync(tools.PathOf(ToolId.Ffprobe), path, ct);

    /// <summary>What a track becomes in this mode: codec, kb/s, channels.</summary>
    public static (string Codec, int Kbps, int Channels) Target(Track t, AudioOptions o)
    {
        int ch = t.Channels > 0 ? t.Channels : 2;
        return o.Mode switch
        {
            // AC3 stops at 5.1, so 7.1 stays 7.1 as AAC.
            AudioMode.SmartPlex => ch <= 2 ? ("aac", 256, ch) : ch >= 8 ? ("aac", 448, 8) : ("ac3", 640, Math.Min(ch, 6)),
            AudioMode.AacStereo => ("aac", 256, 2),
            AudioMode.Ac3Surround => ("ac3", 640, Math.Min(ch, 6)),
            AudioMode.CustomAac => ("aac", Math.Clamp(o.AacKbps, 32, 1536), o.ForceStereo ? 2 : ch),
            _ => ("ac3", Math.Clamp(o.Ac3Kbps, 32, 640), Math.Min(ch, 6)),
        };
    }

    /// <summary>The ffmpeg filter that makes a track 7.1. Dolby Atmos comes as 5.1 plus two height speakers; AAC has no such
    /// layout, and ffmpeg's own conversion leaves the back speakers silent and turns everything down: put the heights
    /// there, the rest as it was. (Not with "pan": it takes this for a plain reorder and then converts the layout again.)</summary>
    public static string SevenOne(Track t) => t.Channels == 8 && t.ChannelLayout?.StartsWith("5.1.2", StringComparison.Ordinal) == true
        ? "channelmap=map=0|1|2|3|6|7|4|5:channel_layout=7.1"
        : "aformat=channel_layouts=7.1";

    /// <summary>Formats every Plex player plays directly (the Windows and Mac apps, TVs, browsers): in Smart Plex mode
    /// these are kept whatever their channels or bitrate. Re-encoding them would lose a little quality and gain nothing.</summary>
    public static readonly IReadOnlySet<string> PlexReady = new HashSet<string> { "aac", "ac3", "eac3", "mp3" };

    public static bool PlaysInPlex(Track t, AudioOptions o) => o.Mode == AudioMode.SmartPlex && PlexReady.Contains(Codecs.Key(t.Codec));

    /// <summary>Already in the target codec with the target channels, and no bigger than the target bitrate.</summary>
    public static bool Compatible(Track t, (string Codec, int Kbps, int Channels) target) =>
        Codecs.Key(t.Codec) == target.Codec
        && (t.Channels == 0 ? 2 : t.Channels) == target.Channels
        && (t.BitRate == 0 || t.BitRate <= target.Kbps * 1000L * 105 / 100);

    public FilePlan Plan(MediaInfo info, object options, IReadOnlyDictionary<int, TrackAction>? overrides = null)
    {
        var o = (AudioOptions)options;
        var changes = new List<TrackChange>();
        var notes = new List<string>();
        long estimate = info.Size;
        foreach (var t in info.Tracks)
        {
            if (t.Type != TrackType.Audio)
            {
                changes.Add(new TrackChange { Track = t, Action = TrackAction.Keep, Recommended = TrackAction.Keep, Why = "Copied as it is" });
                continue;
            }
            var target = Target(t, o);
            bool playsInPlex = o.SkipCompatible && PlaysInPlex(t, o);
            bool compatible = playsInPlex || o.SkipCompatible && Compatible(t, target);
            var rec = compatible ? TrackAction.Keep : TrackAction.Convert;
            var act = overrides != null && overrides.TryGetValue(t.Id, out var a) && a is TrackAction.Keep or TrackAction.Convert ? a : rec;
            var why = playsInPlex
                ? $"{Codecs.Friendly(t.Codec)} {t.ChannelsText} plays directly in Plex: copied as it is"
                : compatible
                ? $"Already {target.Codec.ToUpperInvariant()} {TrackChange.ChannelsName(target.Channels)}{(t.BitRate > 0 ? $" at {t.BitRate / 1000} kb/s" : "")}: copied, not encoded again"
                : $"{Codecs.Friendly(t.Codec)} {t.ChannelsText} → {target.Codec.ToUpperInvariant()} {target.Kbps}k {TrackChange.ChannelsName(target.Channels)}"
                  + (target.Channels < t.Channels ? " (downmixed)" : "");
            var newName = act == TrackAction.Convert && StaleTitle(t.Name) ? "" : null;
            changes.Add(new TrackChange
            {
                Track = t, Action = act, Recommended = rec, Choices = [TrackAction.Convert, TrackAction.Keep], Why = why,
                TargetCodec = act == TrackAction.Convert ? target.Codec : null,
                TargetKbps = act == TrackAction.Convert ? target.Kbps : 0,
                TargetChannels = act == TrackAction.Convert ? target.Channels : 0,
                NewName = newName,
            });
            if (act == TrackAction.Convert)
            {
                long before = TaskHelpers.Bytes(t, info.DurationSeconds);
                if (before == 0) notes.Add("Some tracks don't say their bitrate; the size after is a rough guess.");
                estimate += (long)(target.Kbps * 1000 / 8.0 * info.DurationSeconds) - before;
            }
        }

        var audio = changes.Where(c => c.Track.Type == TrackType.Audio).ToList();
        int convert = audio.Count(c => c.Action == TrackAction.Convert);
        FileAction action;
        string why2;
        if (audio.Count == 0) { action = FileAction.NoChange; why2 = "No audio"; }
        else if (convert == 0) { action = FileAction.NoChange; why2 = "Audio already compatible"; }
        else
        {
            action = FileAction.Rewrite;
            why2 = convert == audio.Count ? $"Convert {Plural(convert, "audio track")}" : $"Convert {convert} of {audio.Count} audio tracks";
        }
        return new FilePlan
        {
            Path = info.Path, TaskId = Id, Info = info, Action = action, Why = why2, Tracks = changes,
            NewTitle = action == FileAction.Rewrite && info.Title != TaskHelpers.CleanTitle(info.Path) ? TaskHelpers.CleanTitle(info.Path) : null,
            OutputPath = info.Path, Size = info.Size, EstimatedSize = Math.Max(0, estimate), Notes = notes.Distinct().ToList(),
            // ffmpeg carries the tags over (and adds its own); only a tag-free MKV comes out tag-free.
            TagsAfter = action == FileAction.Rewrite ? info.HasTags || !info.IsMatroska : null,
        };
    }

    private static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";

    /// <summary>A title that describes the old audio ("DTS-HD MA 7.1", "TrueHD Atmos") and would be wrong after converting.
    /// Titles such as "Commentary" are kept.</summary>
    internal static bool StaleTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && CodecWords().IsMatch(title);

    [GeneratedRegex(@"(?i)\b(dts(-?(hd|x|es))?|ma|truehd|atmos|flac|pcm|lpcm|ac-?3|e-?ac-?3|dd\+?|ddp|dolby|aac|opus|mp3|[1-9]\.[01]|stereo|mono|surround|\d{2,4}\s*kbps|\d{2,4}k)\b")]
    private static partial Regex CodecWords();

    private static readonly Regex StatsTag = new(@"^(BPS|NUMBER_OF_BYTES|NUMBER_OF_FRAMES|DURATION|_STATISTICS_\w+|SOURCE_ID)(-\w+)?$", RegexOptions.IgnoreCase);

    public IReadOnlyList<ToolStep> Steps(FilePlan plan, object options, string target)
    {
        var info = plan.Info!;
        bool mp4 = !info.IsMatroska;
        var steps = new List<ToolStep>();
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", plan.Path, "-map", "0" };
        if (mp4) a.AddRange(["-map", "-0:d?"]); // MP4 timecode/data streams can't be copied back
        // A cover picture in an MKV is an attachment that ffmpeg shows as a video stream, and its Matroska writer
        // refuses to copy it ("Received a packet for an attachment stream"). So: save each picture next to the
        // result, leave it out of the ffmpeg pass, and attach it again with mkvpropedit afterwards.
        var pictures = mp4 ? [] : CoverPictures(info, target);
        foreach (var (track, file, _, _) in pictures)
        {
            steps.Add(new ToolStep(ToolId.Ffmpeg,
                ["-hide_banner", "-nostdin", "-y", "-i", plan.Path, "-map", $"0:{track.Id}", "-c", "copy", "-frames:v", "1", "-f", "image2", "-update", "1", file],
                ProgressKind.None, Leftovers: [file]));
            a.AddRange(["-map", $"-0:{track.Id}"]);
        }
        // -copyinkf: without it ffmpeg leaves out every picture before the first one marked as a place to jump to,
        // and the whole picture track when none is marked.
        a.AddRange(["-map_metadata", "0", "-map_chapters", "0", "-c", "copy", "-copyinkf:v"]);
        foreach (var c in plan.Tracks.Where(c => c.Track.Type == TrackType.Audio && c.Action == TrackAction.Convert))
        {
            int i = c.Track.TypeIndex;
            // Keeps the timestamps even where the source has damaged packets the decoder drops (old WMA, AVI MP3):
            // without it the result can have repeated timestamps, which players stumble on.
            a.AddRange([$"-filter:a:{i}", "aresample=async=1" + (c.TargetChannels == 8 ? "," + SevenOne(c.Track) : "")]);
            a.AddRange([$"-c:a:{i}", c.TargetCodec!, $"-b:a:{i}", $"{c.TargetKbps}k"]);
            if (c.TargetChannels != (c.Track.Channels == 0 ? 2 : c.Track.Channels)) a.AddRange([$"-ac:a:{i}", c.TargetChannels.ToString()]);
            if (c.NewName != null) a.AddRange([$"-metadata:s:a:{i}", "title="]);
            foreach (var key in c.Track.TagKeys.Where(k => StatsTag.IsMatch(k)))
                a.AddRange([$"-metadata:s:a:{i}", key + "="]);
        }
        a.AddRange(["-metadata", "title=" + (plan.NewTitle ?? info.Title ?? TaskHelpers.CleanTitle(plan.Path))]);
        a.AddRange(["-max_muxing_queue_size", "4096", "-progress", "pipe:1", "-nostats", "-f", mp4 ? "mp4" : "matroska", target]);
        steps.Add(new ToolStep(ToolId.Ffmpeg, a, ProgressKind.Ffmpeg));
        if (pictures.Count > 0)
        {
            var add = new List<string> { target };
            foreach (var (_, file, name, mime) in pictures)
                add.AddRange(["--attachment-name", name, "--attachment-mime-type", mime, "--add-attachment", file]);
            steps.Add(new ToolStep(ToolId.Mkvpropedit, add, ProgressKind.None));
        }
        // ffmpeg's Matroska writer adds tags of its own (ENCODER, and DURATION on every track). A file that had none,
        // like one the light cleaner tidied, should come out with none: they'd only be cleaned up again.
        if (!mp4 && !info.HasTags) steps.Add(new ToolStep(ToolId.Mkvpropedit, [target, "--tags", "all:"], ProgressKind.None, Optional: true));
        return steps;
    }

    /// <summary>The cover pictures of an MKV, each with the file it's saved to on the way through, its name and type.</summary>
    internal static List<(Track Track, string File, string Name, string Mime)> CoverPictures(MediaInfo info, string target)
    {
        var dir = Path.GetDirectoryName(target) ?? "";
        var list = new List<(Track, string, string, string)>();
        foreach (var t in info.Tracks.Where(t => t.AttachedPicture))
        {
            var (ext, mime) = t.Codec.ToLowerInvariant() switch
            {
                "png" => (".png", "image/png"),
                "bmp" => (".bmp", "image/bmp"),
                "webp" => (".webp", "image/webp"),
                "gif" => (".gif", "image/gif"),
                _ => (".jpg", "image/jpeg"),
            };
            var name = string.IsNullOrWhiteSpace(t.AttachmentName) ? "cover" + ext : t.AttachmentName!;
            // Hidden, beside the new file, and named like ReelPrep's other part-done files, so a crash leaves
            // nothing that looks like part of the library.
            var file = Path.Join(dir, "." + Path.GetFileName(target).TrimStart('.') + $".cover{t.Id}" + Paths.PartialSuffix);
            list.Add((t, file, name, string.IsNullOrWhiteSpace(t.AttachmentMime) ? mime : t.AttachmentMime!));
        }
        return list;
    }

    public VerifyResult Verify(FilePlan plan, MediaInfo output)
    {
        var input = plan.Info!;
        int vIn = input.Of(TrackType.Video).Count(), vOut = output.Of(TrackType.Video).Count();
        if (vIn != vOut) return VerifyResult.Fail($"Video stream count changed: {vIn} before, {vOut} after.");
        var audioIn = plan.Tracks.Where(c => c.Track.Type == TrackType.Audio).ToList();
        var audioOut = output.Audio.ToList();
        if (audioIn.Count != audioOut.Count) return VerifyResult.Fail($"Audio stream count changed: {audioIn.Count} before, {audioOut.Count} after.");
        for (int i = 0; i < audioIn.Count; i++)
        {
            var want = audioIn[i];
            var got = audioOut[i];
            var codec = want.Action == TrackAction.Convert ? want.TargetCodec! : Codecs.Key(want.Track.Codec);
            if (Codecs.Key(got.Codec) != codec) return VerifyResult.Fail($"Audio {i + 1} is {got.Codec}; expected {codec}.");
            int ch = want.Action == TrackAction.Convert ? want.TargetChannels : want.Track.Channels;
            if (ch > 0 && got.Channels != ch) return VerifyResult.Fail($"Audio {i + 1} has {got.Channels} channels; expected {ch}.");
            if (!got.Language.Equals(want.Track.Language, StringComparison.OrdinalIgnoreCase))
                return VerifyResult.Fail($"Audio {i + 1} has language {got.Language}; expected {want.Track.Language}.");
        }
        int sIn = input.Subtitles.Count(), sOut = output.Subtitles.Count();
        if (sIn != sOut) return VerifyResult.Fail($"Subtitle count changed: {sIn} before, {sOut} after.");
        if (input.IsMatroska && output.Attachments != input.Attachments)
            return VerifyResult.Fail($"{input.Attachments} attachment(s) before, {output.Attachments} after.");
        int pIn = input.Tracks.Count(t => t.AttachedPicture), pOut = output.Tracks.Count(t => t.AttachedPicture);
        if (input.IsMatroska && pIn != pOut) return VerifyResult.Fail($"{pIn} cover picture(s) before, {pOut} after.");
        if (!TaskHelpers.DurationClose(input.DurationSeconds, output.DurationSeconds, 5, 0.02))
            return VerifyResult.Fail($"Length {input.DurationSeconds:F1} s before, {output.DurationSeconds:F1} s after.");
        return VerifyResult.Pass("Readable; stream counts, audio codecs, channels, languages and length verified.");
    }
}
