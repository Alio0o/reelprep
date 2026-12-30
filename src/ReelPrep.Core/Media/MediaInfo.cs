namespace ReelPrep.Core.Media;

public enum TrackType { Video, Audio, Subtitle, Other }

/// <summary>One track (stream) of a video file, as mkvmerge or ffprobe describes it.</summary>
public sealed record Track
{
    /// <summary>mkvmerge's track id, or ffprobe's stream index.</summary>
    public required int Id { get; init; }
    /// <summary>Matroska track number (mkvmerge only; what mkvpropedit's "track:@N" means). 0 when unknown.</summary>
    public int Number { get; init; }
    /// <summary>Position among tracks of the same type (0 = first audio track). ffmpeg's "a:N".</summary>
    public required int TypeIndex { get; init; }
    public required TrackType Type { get; init; }
    /// <summary>Short codec name: "AC-3", "AAC", "SubRip/SRT" (mkvmerge) or "ac3", "aac", "subrip" (ffprobe).</summary>
    public required string Codec { get; init; }
    public string? CodecId { get; init; }
    public int Channels { get; init; }
    public string? ChannelLayout { get; init; }
    /// <summary>Bits per second, from the stream or its statistics tags. 0 when unknown.</summary>
    public long BitRate { get; init; }
    /// <summary>Bytes in the track, from the statistics tags. 0 when unknown.</summary>
    public long Bytes { get; init; }
    /// <summary>The track's own length from its statistics tags (0 when there are none). Can differ from the file's:
    /// a subtitle line after the credits makes that track, and the file, longer than the video.</summary>
    public double DurationSeconds { get; init; }
    /// <summary>ISO 639-2 ("eng") or "und".</summary>
    public string Language { get; init; } = "und";
    /// <summary>BCP 47 ("en-US"), when the file has it.</summary>
    public string? LanguageIetf { get; init; }
    public string? Name { get; init; }
    public bool Default { get; init; }
    public bool Forced { get; init; }
    public bool HearingImpaired { get; init; }
    public bool Commentary { get; init; }
    /// <summary>A cover picture stored as a video stream (MP4); not real video.</summary>
    public bool AttachedPicture { get; init; }
    /// <summary>For a cover picture stored as a Matroska attachment (ffprobe shows it as a video stream): its file
    /// name and MIME type, so it can be attached again after ffmpeg, which can't copy it.</summary>
    public string? AttachmentName { get; init; }
    public string? AttachmentMime { get; init; }
    /// <summary>Video only (ffprobe): "High", "High 10", "Main 10"; the pixel format ("yuv420p10le"); the frame size.</summary>
    public string? Profile { get; init; }
    public string? PixelFormat { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Video only (ffprobe): "progressive", "tt", "bb"…; interlaced video is deinterlaced when it is converted.</summary>
    public string? FieldOrder { get; init; }
    /// <summary>Video only (ffprobe): "bt709", "smpte2084" (HDR10), "arib-std-b67" (HLG); and whether it carries Dolby Vision.</summary>
    public string? ColorTransfer { get; init; }
    public bool DolbyVision { get; init; }
    public bool IsHdr => DolbyVision || ColorTransfer is "smpte2084" or "arib-std-b67";
    /// <summary>Names of the stream's tags (ffprobe), so stale ones can be cleared after converting.</summary>
    public IReadOnlyList<string> TagKeys { get; init; } = [];

    public string ChannelsText => Channels switch
    {
        0 => "",
        1 => "mono",
        2 => "stereo",
        6 => "5.1",
        7 => "6.1",
        8 => "7.1",
        _ => $"{Channels} ch",
    };

    /// <summary>"AC-3 5.1 · eng · 640 kb/s · “English DD 5.1”".</summary>
    public string Describe()
    {
        var parts = new List<string> { Media.Codecs.Friendly(Codec) };
        if (Type == TrackType.Audio && Channels > 0) parts[0] += " " + ChannelsText;
        parts.Add(Language);
        if (BitRate > 0 && Type == TrackType.Audio) parts.Add($"{BitRate / 1000:N0} kb/s");
        if (Forced) parts.Add("forced");
        if (HearingImpaired) parts.Add("SDH");
        if (!string.IsNullOrWhiteSpace(Name)) parts.Add($"“{Name}”");
        return string.Join(" · ", parts);
    }
}

/// <summary>What a probe found in one file.</summary>
public sealed class MediaInfo
{
    public required string Path { get; init; }
    public long Size { get; init; }
    public DateTime ModifiedUtc { get; init; }
    /// <summary>"Matroska", "MP4/QuickTime" (mkvmerge) or "matroska,webm", "mov,mp4,m4a,3gp,3g2,mj2" (ffprobe).</summary>
    public string Container { get; init; } = "";
    /// <summary>The probe could read the file, but the tool can't work on it (e.g. mkvmerge and WMV).</summary>
    public bool Unsupported { get; init; }
    public double DurationSeconds { get; init; }
    public string? Title { get; init; }
    public int GlobalTagEntries { get; init; }
    public int TrackTagEntries { get; init; }
    public int Attachments { get; init; }
    public int Chapters { get; init; }
    public List<Track> Tracks { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    /// <summary>What Compress wrote in the file (<see cref="Compress.CompressMark"/>); empty: nothing; null: not looked at.</summary>
    public string? Mark { get; set; }

    public bool IsMatroska => Container.StartsWith("Matroska", StringComparison.OrdinalIgnoreCase) || Container.StartsWith("matroska", StringComparison.Ordinal);
    public bool IsMp4 => Container.Contains("MP4", StringComparison.OrdinalIgnoreCase) || Container.Contains("mp4", StringComparison.Ordinal);
    public bool HasTags => GlobalTagEntries > 0 || TrackTagEntries > 0;

    public IEnumerable<Track> Of(TrackType type) => Tracks.Where(t => t.Type == type);
    public IEnumerable<Track> Video => Tracks.Where(t => t.Type == TrackType.Video && !t.AttachedPicture);
    public IEnumerable<Track> Audio => Of(TrackType.Audio);
    public IEnumerable<Track> Subtitles => Of(TrackType.Subtitle);
}

public static class Codecs
{
    /// <summary>One name per codec whether mkvmerge or ffprobe reported it.</summary>
    public static string Friendly(string codec) => codec.ToLowerInvariant() switch
    {
        "ac-3" or "ac3" => "AC3",
        "e-ac-3" or "eac3" => "E-AC3",
        "aac" => "AAC",
        "flac" => "FLAC",
        "dts" or "dca" => "DTS",
        "truehd" or "truehd atmos" => "TrueHD",
        "mp3" or "mpeg-1/2 layer 3" or "mp3 (mpeg-1/2 layer 3)" => "MP3",
        "opus" => "Opus",
        "vorbis" => "Vorbis",
        "subrip/srt" or "subrip" => "SRT",
        "substationalpha" or "ass" or "ssa" => "ASS",
        "hdmv pgs" or "hdmv_pgs_subtitle" => "PGS",
        "vobsub" or "dvd_subtitle" => "VobSub",
        "timed text" or "mov_text" => "Timed text",
        "avc/h.264/mpeg-4p10" or "h264" => "H.264",
        "hevc/h.265/mpeg-h" or "hevc" => "HEVC",
        "av1" => "AV1",
        "vp9" => "VP9",
        "mpeg-4p2" or "mpeg4" => "MPEG-4",
        _ when codec.StartsWith("DTS", StringComparison.OrdinalIgnoreCase) => codec.ToUpperInvariant().Replace("-", "-"),
        _ => codec,
    };

    /// <summary>The ffmpeg codec name for a friendly one ("AC3" → "ac3").</summary>
    public static string Key(string codec) => Friendly(codec).ToLowerInvariant().Replace("-", "");
}
