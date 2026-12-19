using ReelPrep.Core.Media;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Tasks;

/// <summary>What converted video is encoded as.</summary>
public enum VideoFormat { H264, Hevc }

public sealed class PlexCheckOptions
{
    /// <summary>Flag PGS and VobSub subtitles: they are pictures, so Plex burns them into the video (a transcode) when shown.</summary>
    public bool FlagImageSubtitles { get; set; } = true;
    /// <summary>Flag styled (ASS/SSA) subtitles: some players (TVs, browsers) make Plex burn them in.</summary>
    public bool FlagStyledSubtitles { get; set; }
    /// <summary>Re-encode video Plex can't play (XviD/DivX, MPEG-2, VC-1, WMV, 10-bit H.264, AV1…) with the NVIDIA encoder.</summary>
    public bool ConvertVideo { get; set; } = true;
    public VideoFormat VideoFormat { get; set; } = VideoFormat.H264;

    public PlexCheckOptions Clone() => (PlexCheckOptions)MemberwiseClone();
}

/// <summary>
/// Plex Direct Play: makes each file play in Plex without the server transcoding it. Video Plex can't play is
/// re-encoded here (NVIDIA NVENC, at the original's bitrate); the audio converter and the light cleaner, taken along,
/// fix the audio and the tracks; whatever would still transcode afterwards is flagged, with the reason.
/// </summary>
public sealed class PlexCheckTask : IMediaTask
{
    public string Id => "plex-direct-play";
    public string Name => "Plex Direct Play";
    public string Description => "Makes files play in Plex without transcoding: converts video and audio that won't, cleans tracks, and flags anything left.";
    public IReadOnlyList<ToolId> AnalyzeTools => [ToolId.Ffprobe];
    public IReadOnlyList<ToolId> RunTools => [ToolId.Ffmpeg, ToolId.Mkvpropedit];

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".ts", ".m2ts", ".mts", ".webm", ".mpg", ".mpeg", ".vob", ".flv", ".ogm",
        ".wmv", ".asf", ".divx", ".3gp", ".rm", ".rmvb", ".mk3d",
    };

    public bool Handles(string extension) => Extensions.Contains(extension);

    public Task<MediaInfo> ProbeAsync(ToolSet tools, string path, CancellationToken ct) =>
        FfprobeProbe.ProbeAsync(tools.PathOf(ToolId.Ffprobe), path, ct);

    /// <summary>
    /// Video Plex can't play is converted (when that's on); otherwise the file is left alone. The issues are the file's
    /// as this step leaves it; in a chain they're worked out on the file as the last step leaves it.
    /// </summary>
    public FilePlan Plan(MediaInfo info, object options, IReadOnlyDictionary<int, TrackAction>? overrides = null)
    {
        var o = (PlexCheckOptions)options;
        var changes = new List<TrackChange>();
        if (o.ConvertVideo)
            foreach (var v in info.Video)
            {
                if (VideoEncode.Reason(v) is not { } reason) continue;
                var recommended = TrackAction.Convert;
                var action = overrides != null && overrides.TryGetValue(v.Id, out var ov) ? ov : recommended;
                int kbps = VideoEncode.TargetKbps(v, info, o.VideoFormat);
                changes.Add(new TrackChange
                {
                    Track = v, Action = action, Recommended = recommended, Choices = [TrackAction.Convert, TrackAction.Keep],
                    Why = $"{reason}: re-encoded to {VideoEncode.FormatName(o.VideoFormat)} at about the original's bitrate",
                    TargetCodec = VideoEncode.CodecOf(o.VideoFormat), TargetKbps = kbps,
                });
            }

        var converting = changes.Where(c => c.Action == TrackAction.Convert).ToList();
        if (converting.Count == 0)
        {
            var issues = PlexRules.Issues(info, o);
            return new FilePlan
            {
                Path = info.Path, TaskId = Id, Info = info, Action = FileAction.NoChange, OutputPath = info.Path, Size = info.Size, EstimatedSize = info.Size,
                Why = issues.Count == 0 ? "Plays directly in Plex" : "Won't direct play: " + string.Join("; ", issues),
                PlexIssues = issues, Tracks = changes,
            };
        }

        bool mp4 = KeepsMp4(info);
        var output = mp4 ? info.Path : Path.ChangeExtension(info.Path, ".mkv");
        long size = info.Size;
        foreach (var c in converting)
        {
            long before = TaskHelpers.Bytes(c.Track, info.DurationSeconds);
            if (before == 0) before = VideoEncode.SourceKbps(c.Track, info) * 1000L / 8 * (long)info.DurationSeconds;
            size += c.TargetKbps * 1000L / 8 * (long)info.DurationSeconds - before;
        }
        var first = converting[0];
        var why = $"{VideoEncode.Reason(first.Track)}: convert to {VideoEncode.FormatName(o.VideoFormat)} at {first.TargetKbps:N0} kb/s";
        var plan = new FilePlan
        {
            Path = info.Path, TaskId = Id, Info = info, Action = FileAction.Rewrite, OutputPath = output, Size = info.Size,
            EstimatedSize = Math.Max(size, info.Size / 4), Why = why, Tracks = changes,
            Notes = VideoEncode.SourceKbpsKnown(first.Track) ? [] : ["The video's bitrate isn't stored in the file; it was worked out from the file's size."],
        };
        return new FilePlan
        {
            Path = plan.Path, TaskId = Id, Info = info, Action = plan.Action, OutputPath = output, Size = plan.Size, EstimatedSize = plan.EstimatedSize,
            Why = why, Tracks = changes, Notes = plan.Notes, PlexIssues = PlexRules.Issues(PlanEffects.Apply(info, plan), o),
        };
    }

    /// <summary>MP4 stays MP4, as with the light cleaner; anything else becomes MKV.</summary>
    internal static bool KeepsMp4(MediaInfo info) =>
        info.IsMp4 && Path.GetExtension(info.Path).ToLowerInvariant() is ".mp4" or ".m4v";

    public IReadOnlyList<ToolStep> Steps(FilePlan plan, object options, string target)
    {
        var o = (PlexCheckOptions)options;
        var info = plan.Info!;
        bool mp4 = KeepsMp4(info);
        var steps = new List<ToolStep>();
        var pre = new List<string> { "-hide_banner", "-nostdin", "-y" };
        if (Path.GetExtension(info.Path).ToLowerInvariant() is ".avi" or ".divx" or ".vob" or ".mpg" or ".mpeg" or ".ts" or ".m2ts" or ".mts")
            pre.AddRange(["-fflags", "+genpts"]); // old containers often lack timestamps that MKV needs
        var a = new List<string>(pre) { "-i", plan.Path, "-map", "0", "-map", "-0:d?" };
        // Cover pictures in an MKV are attachments ffmpeg can't copy: saved, left out, attached again afterwards.
        var pictures = info.IsMatroska && !mp4 ? AudioConverterTask.CoverPictures(info, target) : [];
        foreach (var (track, file, _, _) in pictures)
        {
            steps.Add(new ToolStep(ToolId.Ffmpeg,
                ["-hide_banner", "-nostdin", "-y", "-i", plan.Path, "-map", $"0:{track.Id}", "-c", "copy", "-frames:v", "1", "-f", "image2", "-update", "1", file],
                ProgressKind.None, Leftovers: [file]));
            a.AddRange(["-map", $"-0:{track.Id}"]);
        }
        if (!info.IsMatroska && !mp4) a.AddRange(["-map", "-0:t?"]); // AVI/TS "attachments" aren't real ones
        a.AddRange(["-map_metadata", "0", "-map_chapters", "0", "-c", "copy"]);
        var gpu = new List<string>(a);
        var cpu = new List<string>(a);
        foreach (var c in plan.Tracks.Where(c => c.Track.Type == TrackType.Video && c.Action == TrackAction.Convert))
        {
            gpu.AddRange(VideoEncode.Args(c, o.VideoFormat, gpu: true));
            cpu.AddRange(VideoEncode.Args(c, o.VideoFormat, gpu: false));
        }
        var tail = new List<string>(); // the title and tags are carried over as they are (the cleaner tidies them)
        // A subtitle format MP4 can't hold is turned into its own text format.
        if (mp4) tail.AddRange(["-c:s", "mov_text"]);
        tail.AddRange(["-max_muxing_queue_size", "4096", "-progress", "pipe:1", "-nostats", "-f", mp4 ? "mp4" : "matroska", target]);
        gpu.AddRange(tail);
        cpu.AddRange(tail);
        var fallback = new ToolStep(ToolId.Ffmpeg, cpu, ProgressKind.Ffmpeg);
        steps.Add(new ToolStep(ToolId.Ffmpeg, gpu, ProgressKind.Ffmpeg, Fallback: fallback, FallbackOn: VideoEncode.GpuErrors));
        if (pictures.Count > 0)
        {
            var add = new List<string> { target };
            foreach (var (_, file, name, mime) in pictures)
                add.AddRange(["--attachment-name", name, "--attachment-mime-type", mime, "--add-attachment", file]);
            steps.Add(new ToolStep(ToolId.Mkvpropedit, add, ProgressKind.None));
        }
        if (!mp4 && !info.HasTags) steps.Add(new ToolStep(ToolId.Mkvpropedit, [target, "--tags", "all:"], ProgressKind.None, Optional: true));
        return steps;
    }

    public VerifyResult Verify(FilePlan plan, MediaInfo output)
    {
        if (!plan.ChangesSomething) return VerifyResult.Pass("Checked only; nothing changed.");
        var input = plan.Info!;
        var vIn = input.Video.ToList();
        var vOut = output.Video.ToList();
        if (vIn.Count != vOut.Count) return VerifyResult.Fail($"Video stream count changed: {vIn.Count} before, {vOut.Count} after.");
        for (int i = 0; i < vIn.Count; i++)
        {
            var c = plan.Tracks.FirstOrDefault(t => t.Track.Id == vIn[i].Id && t.Action == TrackAction.Convert);
            var want = c != null ? Codecs.Key(c.TargetCodec!) : Codecs.Key(vIn[i].Codec);
            if (Codecs.Key(vOut[i].Codec) != want) return VerifyResult.Fail($"Video {i + 1} is {vOut[i].Codec}; expected {want}.");
            if (c != null && vOut[i].Height > 0 && Math.Abs(vOut[i].Height - vIn[i].Height) > 1)
                return VerifyResult.Fail($"Video {i + 1} is {vOut[i].Width}×{vOut[i].Height}; expected {vIn[i].Width}×{vIn[i].Height}.");
        }
        var aIn = input.Audio.ToList();
        var aOut = output.Audio.ToList();
        if (aIn.Count != aOut.Count) return VerifyResult.Fail($"Audio stream count changed: {aIn.Count} before, {aOut.Count} after.");
        for (int i = 0; i < aIn.Count; i++)
        {
            if (Codecs.Key(aIn[i].Codec) != Codecs.Key(aOut[i].Codec)) return VerifyResult.Fail($"Audio {i + 1} is {aOut[i].Codec}; expected {aIn[i].Codec}.");
            if (aIn[i].Channels > 0 && aOut[i].Channels != aIn[i].Channels) return VerifyResult.Fail($"Audio {i + 1} has {aOut[i].Channels} channels; expected {aIn[i].Channels}.");
        }
        int sIn = input.Subtitles.Count(), sOut = output.Subtitles.Count();
        if (sIn != sOut) return VerifyResult.Fail($"Subtitle count changed: {sIn} before, {sOut} after.");
        if (input.IsMatroska && output.Attachments != input.Attachments)
            return VerifyResult.Fail($"{input.Attachments} attachment(s) before, {output.Attachments} after.");
        if (!TaskHelpers.DurationClose(input.DurationSeconds, output.DurationSeconds, 5, 0.02))
            return VerifyResult.Fail($"Length {input.DurationSeconds:F1} s before, {output.DurationSeconds:F1} s after.");
        var v = vOut.FirstOrDefault();
        return VerifyResult.Pass($"Video re-encoded to {Codecs.Friendly(v?.Codec ?? "?")}; stream counts, sizes, audio and length verified.");
    }
}

/// <summary>How video Plex can't play is re-encoded: NVIDIA NVENC (the CPU encoder when there's no NVIDIA card),
/// at about the bitrate the original has, so the file stays the size it was and the picture keeps its quality.</summary>
public static class VideoEncode
{
    /// <summary>ffmpeg's messages when the NVIDIA encoder can't be used; then the CPU encoder is used instead.</summary>
    public static readonly IReadOnlyList<string> GpuErrors = ["nvenc", "cuda", "No capable devices", "OpenEncodeSession", "Cannot load nv"];

    public static string CodecOf(VideoFormat f) => f == VideoFormat.Hevc ? "hevc" : "h264";
    public static string FormatName(VideoFormat f) => f == VideoFormat.Hevc ? "H.265" : "H.264";

    /// <summary>Why a video track has to be re-encoded for Plex, or null when it plays as it is (or can't be helped).</summary>
    public static string? Reason(Track v)
    {
        if (v.Width > 4096 || v.Height > 2304) return null; // bigger than 4K: H.264 can't, and it's flagged anyway
        var codec = v.Codec.ToLowerInvariant();
        if (PlexRules.OldVideo.TryGetValue(codec, out var old)) return $"{old} video";
        if (codec == "h264" && PlexRules.ProblemH264(v)) return $"{(PlexRules.TenBit(v) ? "10-bit" : v.Profile)} H.264 video";
        if (codec == "av1") return "AV1 video";
        if (codec is not ("h264" or "hevc" or "vp9")) return $"{Codecs.Friendly(v.Codec)} video";
        return null;
    }

    public static bool SourceKbpsKnown(Track v) => v.BitRate > 0 || v.Bytes > 0;

    /// <summary>The video's bitrate: stored in the file, or worked out from the file's size less its audio.</summary>
    public static int SourceKbps(Track v, MediaInfo info)
    {
        if (v.BitRate > 0) return (int)(v.BitRate / 1000);
        if (v.Bytes > 0 && info.DurationSeconds > 0) return (int)(v.Bytes * 8 / info.DurationSeconds / 1000);
        if (info.Size <= 0 || info.DurationSeconds <= 0) return 0;
        double total = info.Size * 8 / info.DurationSeconds / 1000 * 0.97; // less the container's own overhead
        foreach (var a in info.Audio) total -= a.BitRate > 0 ? a.BitRate / 1000.0 : a.Channels > 2 ? 448 : 192;
        return (int)Math.Max(total, 0);
    }

    /// <summary>
    /// The bitrate to encode at: the original's, so the file stays about the same size. H.264 is more efficient than
    /// the old formats, so at the same bitrate it looks at least as good. A format more efficient than H.264 (AV1)
    /// needs more to look the same; very wasteful ones (Motion JPEG, ProRes, DV) are capped at what's plenty for the size.
    /// </summary>
    public static int TargetKbps(Track v, MediaInfo info, VideoFormat format)
    {
        int source = SourceKbps(v, info);
        var codec = v.Codec.ToLowerInvariant();
        double factor = codec switch
        {
            "av1" => format == VideoFormat.Hevc ? 1.2 : 1.6,
            "h264" => format == VideoFormat.Hevc ? 1.0 : 1.15, // 10-bit to 8-bit H.264 needs a little more
            "mjpeg" or "prores" or "dvvideo" => 0.3,
            _ => 1.0,
        };
        int height = v.Height > 0 ? v.Height : 720;
        int cap = height <= 576 ? 4000 : height <= 720 ? 8000 : height <= 1080 ? 15000 : 40000;
        int target = source > 0 ? (int)(source * factor) : cap / 2;
        return Math.Clamp(target, 300, cap);
    }

    /// <summary>ffmpeg options for one video track: encoder, bitrate, and filters (deinterlace, even size).</summary>
    public static List<string> Args(TrackChange c, VideoFormat format, bool gpu)
    {
        var v = c.Track;
        int i = v.TypeIndex;
        int kbps = c.TargetKbps;
        bool hevc = format == VideoFormat.Hevc;
        bool tenBit = hevc && PlexRules.TenBit(v);
        var args = new List<string>();
        // Interlaced frames (DVD MPEG-2, VC-1, TV) are deinterlaced; progressive ones pass through untouched.
        var filters = new List<string> { "bwdif=mode=send_frame:deint=interlaced" };
        if (v.Width % 2 == 1 || v.Height % 2 == 1) filters.Add("crop=trunc(iw/2)*2:trunc(ih/2)*2");
        filters.Add(tenBit ? "format=p010le" : "format=yuv420p");
        args.AddRange([$"-filter:v:{i}", string.Join(",", filters)]);
        if (gpu)
        {
            args.AddRange([$"-c:v:{i}", hevc ? "hevc_nvenc" : "h264_nvenc", $"-preset:v:{i}", "p5", $"-tune:v:{i}", "hq", $"-rc:v:{i}", "vbr",
                $"-spatial-aq:v:{i}", "1", $"-temporal-aq:v:{i}", "1", $"-rc-lookahead:v:{i}", "20", $"-bf:v:{i}", "3",
                $"-profile:v:{i}", hevc ? (tenBit ? "main10" : "main") : "high"]);
        }
        else
        {
            args.AddRange([$"-c:v:{i}", hevc ? "libx265" : "libx264", $"-preset:v:{i}", "fast"]);
            if (!hevc) args.AddRange([$"-profile:v:{i}", "high"]);
        }
        args.AddRange([$"-b:v:{i}", $"{kbps}k", $"-maxrate:v:{i}", $"{kbps * 2}k", $"-bufsize:v:{i}", $"{kbps * 4}k"]);
        if (hevc) args.AddRange([$"-tag:v:{i}", "hvc1"]); // what Apple players and Plex expect for H.265
        // The original's statistics tags (bitrate, size) no longer apply.
        foreach (var key in v.TagKeys.Where(k => k.StartsWith("NUMBER_OF_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("BPS", StringComparison.OrdinalIgnoreCase)
                                                 || k.StartsWith("DURATION", StringComparison.OrdinalIgnoreCase) || k.StartsWith("_STATISTICS", StringComparison.OrdinalIgnoreCase)))
            args.AddRange([$"-metadata:s:v:{i}", key + "="]);
        return args;
    }
}

/// <summary>
/// What makes Plex transcode, for the players the library is watched on (Plex for Windows and Mac, TV apps, browsers).
/// Direct play needs a container, video, audio and shown subtitles every one of them can take as they are.
/// </summary>
public static class PlexRules
{
    private static readonly HashSet<string> GoodContainers = new(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".m4v" };

    internal static readonly Dictionary<string, string> OldVideo = new(StringComparer.OrdinalIgnoreCase)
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
            else if (codec == "h264" && ProblemH264(v))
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

    internal static bool ProblemH264(Track v) =>
        TenBit(v) || (v.Profile ?? "").Contains("High 10") || (v.Profile ?? "").Contains("4:2:2") || (v.Profile ?? "").Contains("4:4:4");

    internal static bool TenBit(Track v) => v.PixelFormat is { } p && (p.Contains("10") || p.Contains("12"));
}
