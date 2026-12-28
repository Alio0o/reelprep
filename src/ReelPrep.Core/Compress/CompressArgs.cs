using System.Globalization;
using ReelPrep.Core.Media;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Core.Compress;

/// <summary>The ffmpeg arguments Compress uses. Pure, so they can be tested without encoding.</summary>
public static class CompressArgs
{
    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Deinterlace, HDR to normal colour, scale: everything that happens to the picture before encoding.</summary>
    public static string Filters(CompressPlan p, EncoderInfo enc) => Filters(p.Video, p.Interlaced, p.Width, p.Height, p.Scales, enc);

    public static string Filters(Track video, bool interlaced, int width, int height, bool scales, EncoderInfo enc)
    {
        var f = new List<string>();
        if (interlaced) f.Add("bwdif=mode=send_frame");
        string size = $"{width}:{height}";
        if (video.IsHdr && enc.HdrOnGraphics)
            f.Add($"libplacebo=w={width}:h={height}:colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=tv:tonemapping=bt.2390:format=yuv420p10le");
        else if (video.IsHdr)
        {
            var transfer = video.ColorTransfer == "arib-std-b67" ? "arib-std-b67" : "smpte2084";
            f.Add($"scale={size}:flags=lanczos,setparams=colorspace=bt2020nc:color_primaries=bt2020:color_trc={transfer}:range=tv,"
                  + "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv");
        }
        else if (scales) f.Add($"scale={size}:flags=lanczos");
        f.Add("format=yuv420p10le");
        return string.Join(",", f);
    }

    /// <summary>Frames between the places a player can jump to: about 4 seconds. The usual 250 (10 seconds) makes jumping coarse; this costs a few percent.</summary>
    private const string KeyframeEvery = "96";

    public static List<string> Encoder(EncodeSetting s, EncoderInfo enc, bool card)
    {
        List<string> a;
        if (card)
        {
            a = ["-c:v", "hevc_nvenc", "-preset", "p7", "-profile:v", "main10", "-tune", enc.BestTune ? "uhq" : "hq", "-multipass", "fullres", "-rc", "vbr",
                 "-rc-lookahead", "32", "-g", KeyframeEvery];
            // "uhq" turns the adaptive quantisation and B-frame references on by itself.
            if (!enc.BestTune) a.AddRange(["-spatial-aq", "1", "-temporal-aq", "1"]);
            if (s.Kbps is { } k) a.AddRange(["-b:v", $"{k}k", "-maxrate", $"{k * 4}k", "-bufsize", $"{k * 8}k"]);
            else a.AddRange(["-b:v", "0", "-cq", N(s.Quality)]);
        }
        else
        {
            a = ["-c:v", "libx265", "-preset", "medium", "-profile:v", "main10", "-x265-params", "log-level=error:keyint=" + KeyframeEvery];
            if (s.Kbps is { } k) a.AddRange(["-b:v", $"{k}k", "-maxrate", $"{k * 4}k", "-bufsize", $"{k * 8}k"]);
            // x265's scale sits lower than the card's for the same quality.
            else a.AddRange(["-crf", N(Math.Max(0, s.Quality - 7))]);
        }
        return a;
    }

    /// <summary>The whole file, written to <paramref name="target"/>.</summary>
    public static List<string> Full(CompressPlan p, EncodeSetting s, EncoderInfo enc, bool card, string target)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-progress", "pipe:1", "-nostats" };
        if (card) a.AddRange(["-hwaccel", "cuda"]);
        a.AddRange(["-i", p.Info.Path, .. LooseRunner.Inputs(p.Merge), "-map", $"0:{p.Video.Id}"]);
        AddRest(a, p, () => a.AddRange(["-vf", Filters(p, enc), .. Encoder(s, enc, card), "-metadata:s:v:0", "title=Video"]));
        a.AddRange(["-max_muxing_queue_size", "9999", "-f", "matroska", target]);
        return a;
    }

    /// <summary>One part of the picture, starting at time 0. Frames are given to parts by their own times, half a frame
    /// away from the cut, so none is lost or doubled.</summary>
    public static List<string> Part(CompressPlan p, EncodeSetting s, EncoderInfo enc, PartPlan parts, int part, string target)
    {
        double start = parts.StartOf(part), half = parts.FrameTime / 2;
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-progress", "pipe:1", "-nostats", "-hwaccel", "cuda", "-copyts" };
        if (part > 0) a.AddRange(["-ss", Exact(Math.Max(0, start - half - parts.Origin))]);
        a.AddRange(["-i", p.Info.Path, "-map", $"0:{p.Video.Id}", "-an", "-sn", "-dn", "-map_chapters", "-1"]);
        var trim = $"trim=start={Exact(start - half)}" + (parts.EndOf(part) is { } end ? $":end={Exact(end - half)}" : "");
        a.AddRange(["-vf", $"{trim},setpts=PTS-({Exact(start)})/TB,{Filters(p, enc)}", .. Encoder(s, enc, true), "-f", "matroska", target]);
        return a;
    }

    /// <summary>Everything but the picture, from the original in one go: sound never has a seam.</summary>
    public static List<string> Rest(CompressPlan p, string target)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-i", p.Info.Path };
        a.AddRange(LooseRunner.Inputs(p.Merge));
        AddRest(a, p, () => { });
        a.AddRange(["-max_muxing_queue_size", "9999", "-f", "matroska", target]);
        return a;
    }

    /// <summary>The list ffmpeg joins the parts from. The lengths are given, so that each part starts exactly where its first frame was.</summary>
    public static string JoinList(PartPlan parts, IReadOnlyList<string> files) => string.Concat(files.Select((f, i) =>
        $"file '{f}'\n" + (parts.EndOf(i) is { } end ? $"duration {Exact(end - parts.StartOf(i))}\n" : "")));

    /// <summary>
    /// Puts the parts one after the other and adds the rest, without converting anything again. Where no subtitle comes for
    /// a while, ffmpeg writes the sound far ahead of the picture: put the result in order with <see cref="Layout"/>, or set
    /// <paramref name="holdBack"/>, which makes ffmpeg wait but can keep much of the film in memory.
    /// </summary>
    public static List<string> Join(CompressPlan p, PartPlan parts, string list, string? rest, string target, bool holdBack)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error", "-copyts",
            "-itsoffset", Exact(parts.First - parts.Origin), "-f", "concat", "-safe", "0", "-i", list };
        if (rest != null) a.AddRange(["-i", rest]);
        a.AddRange(["-map", "0:v:0"]);
        if (rest != null) a.AddRange(["-map", "1", "-map_chapters", "1"]);
        // No -map_metadata here, not even for the video: any of them stops ffmpeg copying the other tracks' languages and names.
        a.AddRange(["-c", "copy", "-metadata", $"title={TaskHelpers.CleanTitle(p.Info.Path)}", "-metadata:s:v:0", "title=Video",
            "-disposition:v:0", p.Video.Default ? "default" : "0"]);
        if (holdBack) a.AddRange(["-max_interleave_delta", "0"]);
        a.AddRange(["-max_muxing_queue_size", "9999", "-f", "matroska", target]);
        return a;
    }

    private static string Exact(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Sound, subtitles, fonts, chapters and the title. <paramref name="video"/> adds the picture's own settings.</summary>
    private static void AddRest(List<string> a, CompressPlan p, Action video)
    {
        foreach (var t in p.Audio) a.AddRange(["-map", $"0:{t.Track.Id}"]);
        foreach (var t in p.Subtitles) a.AddRange(["-map", $"0:{t.Track.Id}"]);
        bool fonts = p.Info.Attachments > 0 && p.Subtitles.Any(t => Codecs.Key(t.Track.Codec) == "ass");
        if (fonts) a.AddRange(["-map", "0:t?"]);
        a.AddRange(["-map_chapters", "0", "-map_metadata:g", "-1", "-map_metadata:s:v", "-1", "-map_metadata:s:a", "-1", "-map_metadata:s:s", "-1"]);
        a.AddRange(["-metadata", $"title={TaskHelpers.CleanTitle(p.Info.Path)}"]);
        video();
        for (int i = 0; i < p.Audio.Count; i++)
        {
            var t = p.Audio[i];
            if (t.Copy) a.AddRange([$"-c:a:{i}", "copy"]);
            else a.AddRange([$"-c:a:{i}", "aac", $"-b:a:{i}", $"{t.Kbps}k", $"-filter:a:{i}", Speakers(t)]);
            a.AddRange([$"-metadata:s:a:{i}", $"language={Iso(t.Track)}", $"-metadata:s:a:{i}", "title=" + (t.Commentary ? "Commentary" : "Audio"),
                        $"-disposition:a:{i}", t.Commentary ? "comment" : i == 0 || p.Audio.Take(i).All(x => x.Commentary) ? "default" : "0"]);
        }
        for (int i = 0; i < p.Subtitles.Count; i++)
        {
            var t = p.Subtitles[i];
            a.AddRange([$"-c:s:{i}", t.ToText ? "srt" : "copy", $"-metadata:s:s:{i}", $"language={Iso(t.Track)}",
                        $"-metadata:s:s:{i}", "title=" + Name(t.Track)]);
            // Off by default: a picture subtitle that turns itself on makes Plex transcode.
            var disposition = string.Join("+", new[] { t.Track.Forced && !t.Picture ? "forced" : "", t.Track.HearingImpaired ? "hearing_impaired" : "" }.Where(d => d.Length > 0));
            a.AddRange([$"-disposition:s:{i}", disposition.Length > 0 ? disposition : "0"]);
        }
        a.AddRange(LooseRunner.Outputs(p.Merge, p.Subtitles.Count, mp4: false));
        if (fonts) a.AddRange(["-c:t", "copy"]);
    }

    /// <summary>As many speakers as the original, up to 7.1.</summary>
    internal static string Speakers(AudioPlan t) => t.Channels switch
    {
        8 => AudioConverterTask.SevenOne(t.Track),
        6 => "aformat=channel_layouts=5.1",
        1 => "aformat=channel_layouts=mono",
        _ => "aformat=channel_layouts=stereo",
    };

    private static string Iso(Track t) => Language.Identify(t).Code;

    private static string Name(Track t)
    {
        var l = Language.Identify(t);
        var name = (l.Known ? l.Label + " " : "") + "Subtitles";
        return t.Forced ? name + " (Forced)" : t.HearingImpaired ? name + " (SDH)" : name;
    }

    /// <summary>Short pieces from all over the film (after the opening, before the end credits), joined without loss, in
    /// the size and colours the new file will have. Every test encode is made from it and measured against it.</summary>
    public static List<string> Reference(CompressPlan p, EncoderInfo enc, IReadOnlyList<(double Start, double Length)> pieces, string target)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-v", "error" };
        bool heavy = enc.GraphicsCard && p.Video.Height > 1088;
        foreach (var (start, length) in pieces) a.AddRange([.. heavy ? (string[])["-hwaccel", "cuda"] : [], "-ss", N(start), "-t", N(length), "-i", p.Info.Path]);
        var filters = Filters(p, enc);
        var graph = string.Concat(pieces.Select((_, i) => $"[{i}:{p.Video.Id}]{filters},settb=AVTB,setpts=PTS-STARTPTS[v{i}];"))
                    + string.Concat(pieces.Select((_, i) => $"[v{i}]")) + $"concat=n={pieces.Count}:v=1:a=0[v]";
        a.AddRange(["-filter_complex", graph, "-map", "[v]", "-fps_mode", "passthrough", "-c:v", "ffv1", "-level", "3", "-slices", "16", "-g", "1", "-f", "matroska", target]);
        return a;
    }

    /// <summary>Many short pieces rather than a few long ones: scenes differ so much that 12 of them can put a film's score
    /// 0.7 off, more than the step between two presets.</summary>
    public static IReadOnlyList<(double Start, double Length)> Pieces(double duration, int count = 32, double length = 2)
    {
        if (duration <= count * length * 1.5) return [(0, Math.Min(duration, 60))];
        return [.. Enumerable.Range(0, count).Select(i => (duration * (0.04 + 0.86 * i / (count - 1)), length))];
    }

    /// <summary>Compares two clips frame by frame; the scores go to <paramref name="log"/> (a bare name: a Windows path's colon breaks ffmpeg's filter syntax).</summary>
    /// <param name="real">Adds a second score, "neg", that gives nothing for sharpening: only for detail that is really there.</param>
    public static List<string> Measure(string encoded, string reference, string log, bool real = false) =>
        ["-hide_banner", "-nostdin", "-v", "error", "-i", encoded, "-i", reference, "-lavfi",
         $"[0:v]format=yuv420p10le,setpts=N/24/TB[a];[1:v]format=yuv420p10le,setpts=N/24/TB[b];[a][b]libvmaf={(real ? "model='version=vmaf_v0.6.1\\:name=vmaf|version=vmaf_v0.6.1neg\\:name=neg':" : "")}log_fmt=json:log_path={log}:n_threads={Math.Clamp(Environment.ProcessorCount - 2, 2, 24)}",
         "-f", "null", "-"];
}
