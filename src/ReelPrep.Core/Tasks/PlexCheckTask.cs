using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Tasks;

public sealed class PlexCheckOptions
{
    /// <summary>Flag PGS and VobSub subtitles: they are pictures, so Plex burns them into the video (a transcode) when shown.</summary>
    public bool FlagImageSubtitles { get; set; } = true;
    /// <summary>Flag styled (ASS/SSA) subtitles: some players (TVs, browsers) make Plex burn them in.</summary>
    public bool FlagStyledSubtitles { get; set; }

    public PlexCheckOptions Clone() => (PlexCheckOptions)MemberwiseClone();
}

/// <summary>
/// Plex Direct Play: checks that each file will play in Plex without the server transcoding it. It changes nothing
/// itself; it takes the audio converter and the light cleaner along (they do the fixing), and flags the files that
/// would still transcode afterwards, with the reason, so they can be dealt with apart.
/// </summary>
public sealed class PlexCheckTask : IMediaTask
{
    public string Id => "plex-direct-play";
    public string Name => "Plex Direct Play";
    public string Description => "Makes files play in Plex without transcoding: converts audio that won't, cleans tracks, and flags video that will still transcode.";
    public IReadOnlyList<ToolId> AnalyzeTools => [ToolId.Ffprobe];
    public IReadOnlyList<ToolId> RunTools => [];

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".ts", ".m2ts", ".mts", ".webm", ".mpg", ".mpeg", ".vob", ".flv", ".ogm",
        ".wmv", ".asf", ".divx", ".3gp", ".rm", ".rmvb", ".mk3d",
    };

    public bool Handles(string extension) => Extensions.Contains(extension);

    public Task<MediaInfo> ProbeAsync(ToolSet tools, string path, CancellationToken ct) =>
        FfprobeProbe.ProbeAsync(tools.PathOf(ToolId.Ffprobe), path, ct);

    /// <summary>On its own: the file as it is. In a chain the issues are worked out on the file as the last step leaves it.</summary>
    public FilePlan Plan(MediaInfo info, object options, IReadOnlyDictionary<int, TrackAction>? overrides = null)
    {
        var issues = PlexRules.Issues(info, (PlexCheckOptions)options);
        return new FilePlan
        {
            Path = info.Path, TaskId = Id, Info = info, Action = FileAction.NoChange, OutputPath = info.Path, Size = info.Size, EstimatedSize = info.Size,
            Why = issues.Count == 0 ? "Plays directly in Plex" : "Won't direct play: " + string.Join("; ", issues),
            PlexIssues = issues,
        };
    }

    public IReadOnlyList<ToolStep> Steps(FilePlan plan, object options, string target) => [];

    public VerifyResult Verify(FilePlan plan, MediaInfo output) => VerifyResult.Pass("Checked only; nothing changed.");
}

/// <summary>
/// What makes Plex transcode, for the players the library is watched on (Plex for Windows and Mac, TV apps, browsers).
/// Direct play needs a container, video, audio and shown subtitles every one of them can take as they are.
/// </summary>
public static class PlexRules
{
    private static readonly HashSet<string> GoodContainers = new(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".m4v" };

    private static readonly Dictionary<string, string> OldVideo = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mpeg2video"] = "MPEG-2", ["mpeg1video"] = "MPEG-1", ["vc1"] = "VC-1", ["wmv3"] = "WMV", ["wmv2"] = "WMV", ["wmv1"] = "WMV",
        ["mpeg4"] = "MPEG-4 Part 2 (XviD/DivX)", ["msmpeg4v3"] = "DivX 3", ["msmpeg4v2"] = "MS MPEG-4", ["h263"] = "H.263",
        ["theora"] = "Theora", ["vp8"] = "VP8", ["mjpeg"] = "Motion JPEG", ["rv40"] = "RealVideo", ["rv30"] = "RealVideo",
        ["flv1"] = "Flash video", ["prores"] = "ProRes", ["dvvideo"] = "DV",
    };

    public static List<string> Issues(MediaInfo info, PlexCheckOptions o)
    {
        var issues = new List<string>();
        var ext = Path.GetExtension(info.Path);
        if (!GoodContainers.Contains(ext)) issues.Add($"{ext.TrimStart('.').ToUpperInvariant()} file: Plex often transcodes it (the light cleaner can make it MKV)");

        foreach (var v in info.Video)
        {
            var codec = v.Codec.ToLowerInvariant();
            if (OldVideo.TryGetValue(codec, out var old)) issues.Add($"{old} video: Plex has to transcode it");
            else if (codec == "h264" && (TenBit(v) || (v.Profile ?? "").Contains("High 10") || (v.Profile ?? "").Contains("4:2:2") || (v.Profile ?? "").Contains("4:4:4")))
                issues.Add($"{(TenBit(v) ? "10-bit" : v.Profile)} H.264 video: most TVs and browsers can't play it");
            else if (codec == "av1") issues.Add("AV1 video: older TVs and some players transcode it");
            else if (codec is not ("h264" or "hevc" or "vp9" or "av1")) issues.Add($"{Codecs.Friendly(v.Codec)} video: Plex may transcode it");
            if (v.Width > 4096 || v.Height > 2304) issues.Add($"{v.Width}×{v.Height} video: bigger than 4K");
        }

        foreach (var a in info.Audio)
            if (!AudioConverterTask.PlexReady.Contains(Codecs.Key(a.Codec)))
                issues.Add($"{Codecs.Friendly(a.Codec)} audio: Plex converts it while playing (tick the audio converter)");

        foreach (var s in info.Subtitles)
        {
            var key = s.Codec.ToLowerInvariant();
            bool image = key.Contains("pgs") || key.Contains("dvd_sub") || key.Contains("vobsub") || key.Contains("dvb_sub");
            bool styled = key is "ass" or "ssa" or "substationalpha";
            if (image && o.FlagImageSubtitles) issues.Add($"{Codecs.Friendly(s.Codec)} subtitles ({s.Language}): pictures, so Plex burns them into the video when shown");
            else if (styled && o.FlagStyledSubtitles) issues.Add($"Styled ASS subtitles ({s.Language}): TVs and browsers make Plex burn them in");
        }
        return issues.Distinct().ToList();
    }

    private static bool TenBit(Track v) => v.PixelFormat is { } p && (p.Contains("10") || p.Contains("12"));
}
