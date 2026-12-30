using System.Globalization;
using System.Text.Json;
using ReelPrep.Core.Tools;

namespace ReelPrep.Core.Media;

public sealed class ProbeException(string message) : Exception(message);

/// <summary>Reads a file's tracks with "mkvmerge -J". Only the headers are read, so it's quick on a NAS too.</summary>
public static class MkvMergeProbe
{
    public static async Task<MediaInfo> ProbeAsync(string mkvmerge, string path, CancellationToken ct = default)
    {
        var fi = new FileInfo(path);
        var r = await ProcessRunner.RunAsync(mkvmerge, ["-J", path], ct: ct);
        if (r.Output.Length == 0) throw new ProbeException(FirstLine(r.All) ?? $"mkvmerge couldn't read the file (exit code {r.ExitCode}).");
        return Parse(r.Output, path, fi.Exists ? fi.Length : 0, fi.Exists ? fi.LastWriteTimeUtc : default);
    }

    internal static MediaInfo Parse(string json, string path, long size = 0, DateTime modified = default)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var errors = Strings(root, "errors");
        var warnings = Strings(root, "warnings");
        var container = root.TryGetProperty("container", out var c) ? c : default;
        bool recognized = container.ValueKind == JsonValueKind.Object && Bool(container, "recognized");
        bool supported = container.ValueKind == JsonValueKind.Object && Bool(container, "supported");
        if (!recognized) throw new ProbeException(errors.FirstOrDefault() ?? "Not a video file mkvmerge recognises.");
        var cprops = container.TryGetProperty("properties", out var cp) ? cp : default;

        var tracks = new List<Track>();
        var counts = new Dictionary<TrackType, int>();
        if (root.TryGetProperty("tracks", out var ts) && ts.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in ts.EnumerateArray())
            {
                var type = Str(t, "type") switch
                {
                    "video" => TrackType.Video,
                    "audio" => TrackType.Audio,
                    "subtitles" => TrackType.Subtitle,
                    _ => TrackType.Other,
                };
                counts[type] = counts.GetValueOrDefault(type) + 1;
                var p = t.TryGetProperty("properties", out var pp) ? pp : default;
                long bps = Long(p, "tag_bps");
                tracks.Add(new Track
                {
                    Id = t.GetProperty("id").GetInt32(),
                    Number = (int)Long(p, "number"),
                    TypeIndex = counts[type] - 1,
                    Type = type,
                    Codec = Str(t, "codec") ?? "?",
                    CodecId = Str(p, "codec_id"),
                    Channels = (int)Long(p, "audio_channels"),
                    BitRate = bps,
                    Bytes = Long(p, "tag_number_of_bytes"),
                    DurationSeconds = TagDuration(Str(p, "tag_duration")),
                    Language = Str(p, "language") ?? "und",
                    LanguageIetf = Str(p, "language_ietf"),
                    Name = Str(p, "track_name"),
                    Default = Bool(p, "default_track"),
                    Forced = Bool(p, "forced_track"),
                    HearingImpaired = Bool(p, "flag_hearing_impaired"),
                    Commentary = Bool(p, "flag_commentary"),
                });
            }
        }

        return new MediaInfo
        {
            Path = path,
            Size = size,
            ModifiedUtc = modified,
            Container = Str(container, "type") ?? "",
            Unsupported = !supported,
            DurationSeconds = Long(cprops, "duration") / 1e9,
            Title = Str(cprops, "title"),
            GlobalTagEntries = SumEntries(root, "global_tags"),
            TrackTagEntries = SumEntries(root, "track_tags"),
            Attachments = root.TryGetProperty("attachments", out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : 0,
            Chapters = root.TryGetProperty("chapters", out var ch) && ch.ValueKind == JsonValueKind.Array ? ch.EnumerateArray().Sum(x => (int)Long(x, "num_entries")) : 0,
            Tracks = tracks,
            Warnings = [.. errors, .. warnings],
        };
    }

    /// <summary>A statistics tag like "00:23:40.044000000" in seconds; 0 when missing or unreadable.</summary>
    internal static double TagDuration(string? s)
    {
        var parts = s?.Split(':');
        if (parts is not { Length: 3 }) return 0;
        return int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
               && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)
               && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec)
            ? h * 3600 + m * 60 + sec : 0;
    }

    private static int SumEntries(JsonElement root, string name) =>
        root.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray().Sum(x => (int)Long(x, "num_entries")) : 0;

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True;

    internal static long Long(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt64(out var n) ? n : (long)v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return 0;
    }

    private static List<string> Strings(JsonElement root, string name) =>
        root.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    internal static string? FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
}

/// <summary>Reads a file's streams with ffprobe (what the audio converter uses, as the script did).</summary>
public static class FfprobeProbe
{
    private const string Entries =
        "format=duration,format_name:format_tags:" +
        "stream=index,codec_type,codec_name,profile,pix_fmt,width,height,field_order,color_transfer,channels,channel_layout,bit_rate:stream_tags:" +
        "stream_disposition=default,forced,hearing_impaired,comment,attached_pic:stream_side_data=dv_profile";

    public static async Task<MediaInfo> ProbeAsync(string ffprobe, string path, CancellationToken ct = default)
    {
        var fi = new FileInfo(path);
        var r = await ProcessRunner.RunAsync(ffprobe, ["-v", "error", "-show_entries", Entries, "-of", "json", path], ct: ct);
        if (!r.Ok || r.Output.Length == 0) throw new ProbeException(MkvMergeProbe.FirstLine(r.Errors) ?? $"ffprobe couldn't read the file (exit code {r.ExitCode}).");
        var info = Parse(r.Output, path, fi.Exists ? fi.Length : 0, fi.Exists ? fi.LastWriteTimeUtc : default);
        // Asked now, while the file is being read anyway: opening it again later is slow on a NAS.
        if (Compress.CompressHistory.MayBe(info)) info.Mark = await Task.Run(() => Compress.CompressMark.Read(path), ct) ?? "";
        return info;
    }

    internal static MediaInfo Parse(string json, string path, long size = 0, DateTime modified = default)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var format = root.TryGetProperty("format", out var f) ? f : default;
        var tracks = new List<Track>();
        var counts = new Dictionary<TrackType, int>();
        int attachments = 0;
        if (root.TryGetProperty("streams", out var ss) && ss.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in ss.EnumerateArray())
            {
                var kind = MkvMergeProbe.Str(s, "codec_type");
                if (kind == "attachment") { attachments++; continue; }
                var type = kind switch
                {
                    "video" => TrackType.Video,
                    "audio" => TrackType.Audio,
                    "subtitle" => TrackType.Subtitle,
                    _ => TrackType.Other,
                };
                counts[type] = counts.GetValueOrDefault(type) + 1;
                var tags = s.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Object ? tg : default;
                var disp = s.TryGetProperty("disposition", out var d) ? d : default;
                var tagKeys = tags.ValueKind == JsonValueKind.Object ? tags.EnumerateObject().Select(p => p.Name).ToList() : [];
                long bitRate = MkvMergeProbe.Long(s, "bit_rate");
                if (bitRate == 0) bitRate = TagLong(tags, "BPS");
                tracks.Add(new Track
                {
                    Id = (int)MkvMergeProbe.Long(s, "index"),
                    TypeIndex = counts[type] - 1,
                    Type = type,
                    Codec = MkvMergeProbe.Str(s, "codec_name") ?? "?",
                    Profile = MkvMergeProbe.Str(s, "profile"),
                    PixelFormat = MkvMergeProbe.Str(s, "pix_fmt"),
                    Width = (int)MkvMergeProbe.Long(s, "width"),
                    Height = (int)MkvMergeProbe.Long(s, "height"),
                    FieldOrder = MkvMergeProbe.Str(s, "field_order"),
                    ColorTransfer = MkvMergeProbe.Str(s, "color_transfer"),
                    DolbyVision = s.TryGetProperty("side_data_list", out var sd) && sd.ValueKind == JsonValueKind.Array && sd.EnumerateArray().Any(x => x.TryGetProperty("dv_profile", out _)),
                    Channels = (int)MkvMergeProbe.Long(s, "channels"),
                    ChannelLayout = MkvMergeProbe.Str(s, "channel_layout"),
                    BitRate = bitRate,
                    Bytes = TagLong(tags, "NUMBER_OF_BYTES"),
                    Language = Tag(tags, "language") ?? "und",
                    Name = Tag(tags, "title"),
                    Default = MkvMergeProbe.Long(disp, "default") == 1,
                    Forced = MkvMergeProbe.Long(disp, "forced") == 1,
                    HearingImpaired = MkvMergeProbe.Long(disp, "hearing_impaired") == 1,
                    Commentary = MkvMergeProbe.Long(disp, "comment") == 1,
                    AttachedPicture = MkvMergeProbe.Long(disp, "attached_pic") == 1,
                    AttachmentName = Tag(tags, "filename"),
                    AttachmentMime = Tag(tags, "mimetype"),
                    TagKeys = Run.SharedNames.Of(tagKeys),
                });
            }
        }
        var durationText = MkvMergeProbe.Str(format, "duration");
        double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration);
        var ftags = format.ValueKind == JsonValueKind.Object && format.TryGetProperty("tags", out var ft) ? ft : default;
        // Tags in the Matroska sense: ffprobe also lists a track's name and language, the file title and the muxer
        // as tags, which aren't.
        static bool Real(string key, params string[] notTags) => !notTags.Any(n => key.Equals(n, StringComparison.OrdinalIgnoreCase));
        int globalTags = ftags.ValueKind == JsonValueKind.Object
            ? ftags.EnumerateObject().Count(p => Real(p.Name, "title", "encoder", "creation_time", "major_brand", "minor_version", "compatible_brands"))
            : 0;
        int trackTags = tracks.Sum(t => t.TagKeys.Count(k => Real(k, "language", "title", "handler_name", "vendor_id", "creation_time")));
        return new MediaInfo
        {
            GlobalTagEntries = globalTags,
            TrackTagEntries = trackTags,
            Path = path,
            Size = size,
            ModifiedUtc = modified,
            Container = MkvMergeProbe.Str(format, "format_name") ?? "",
            DurationSeconds = duration,
            Title = Tag(ftags, "title"),
            Attachments = attachments,
            Tracks = tracks,
        };
    }

    /// <summary>A tag by name, also as "NAME-eng" (how mkvmerge's statistics tags come through ffprobe).</summary>
    private static string? Tag(JsonElement tags, string name)
    {
        if (tags.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in tags.EnumerateObject())
            if ((p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase))
                && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        return null;
    }

    private static long TagLong(JsonElement tags, string name) =>
        long.TryParse(Tag(tags, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
