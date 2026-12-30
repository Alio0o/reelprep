using ReelPrep.Core.Media;
using ReelPrep.Core.Subtitles;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Core.Compress;

public enum CompressPreset
{
    Small,
    /// <summary>Saved as "Library", its name before 1.0, so older settings still load.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Library")] Medium,
    High, Ultra, Custom,
}

public enum EncoderChoice { Auto, GraphicsCard, Processor }

/// <summary>How hard the graphics card works on each picture. Slow and Fastest keep the names saved before 1.4, so older settings still load.</summary>
public enum CompressSpeed
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Normal")] Slow = 1,
    Fast = 2,
    /// <summary>Older settings only; the same as Fast.</summary>
    Fastest = 3,
    Medium = 4,
}

public sealed class CompressOptions
{
    public CompressPreset Preset { get; set; } = CompressPreset.Medium;
    /// <summary>Video bitrate for the Custom preset.</summary>
    public int CustomKbps { get; set; } = 2500;
    /// <summary>The most video bitrate a preset may use, whatever quality it aims for; 0 leaves it to the preset. For grainy sources, where
    /// the last points of score cost a great deal of bitrate.</summary>
    public int MaxKbps { get; set; }
    public EncoderChoice Encoder { get; set; } = EncoderChoice.Auto;
    /// <summary>On the graphics card: quick, or slower for a slightly smaller file of the same quality.</summary>
    public CompressSpeed Speed { get; set; } = CompressSpeed.Fast;
    /// <summary>In a batch, test the first video of each folder only and use its setting for the others like it. Off: every video gets
    /// its own test, as episodes differ a lot. Saved under a new name in 1.5, so that everyone starts with every video tested.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("TestFirstInFolder")]
    public bool TestFirstOnly { get; set; }
    /// <summary>Encode short samples first and measure them against the original, to pick the setting and show what is lost.</summary>
    public bool TestQuality { get; set; } = true;
    public bool KeepOriginals { get; set; } = true;
    public List<string> AudioLanguages { get; set; } = ["eng"];
    public List<string> SubtitleLanguages { get; set; } = ["eng"];
    /// <summary>Subtitle files beside the video go inside the new one, and extras are removed (the choice made in Plex Direct Play).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LooseSubtitles { get; set; }

    public CompressOptions Clone() => new()
    {
        Preset = Preset, CustomKbps = CustomKbps, MaxKbps = MaxKbps, Encoder = Encoder, TestQuality = TestQuality, Speed = Speed, TestFirstOnly = TestFirstOnly, KeepOriginals = KeepOriginals,
        AudioLanguages = [.. AudioLanguages], SubtitleLanguages = [.. SubtitleLanguages], LooseSubtitles = LooseSubtitles,
    };
}

/// <summary>What a preset aims for: a quality score (VMAF, 0–100), held back by a most-ever bitrate at 1080p.
/// <paramref name="StartQuality"/> is the encoder's quality setting to begin the search at, or to use untested.
/// <paramref name="Slack"/>: how far under the score is still good enough. Near the top a third of a point is a lot of bitrate, so it's tighter there.</summary>
public sealed record PresetGoal(double Score, int CapKbps, double StartQuality, double Slack = 0.35)
{
    public static PresetGoal Of(CompressPreset p) => p switch
    {
        CompressPreset.Small => new(92.5, 2200, 33),
        CompressPreset.High => new(97, 6000, 26.7, 0.15),
        CompressPreset.Ultra => new(97.5, 9000, 24.5, 0.15),
        _ => new(95, 4000, 30.5),
    };
}

/// <summary>How the video is encoded: a constant quality (lower is better), or a bitrate when <paramref name="Kbps"/> is set.</summary>
public sealed record EncodeSetting(double Quality, int? Kbps = null)
{
    public override string ToString() => Kbps is { } k ? $"{k:N0} kb/s" : $"quality {Quality:0.#}";
}

/// <summary>One sample encode, measured against the original. Score: the mean over the frames; Low: the 5th percentile (the worst moments).</summary>
public sealed record Trial(EncodeSetting Setting, double VideoKbps, double Score, double Low)
{
    public double Lost => Math.Max(0, 100 - Score);
    /// <summary>A lower score says the test went wrong (other pictures were compared), not that the picture is poor.</summary>
    public bool Believable => Score >= 60;
}

public sealed record AudioPlan(Track Track, bool Copy, int Channels, int Kbps, bool Commentary)
{
    public string Describe() => Copy
        ? $"{Codecs.Friendly(Track.Codec)} {Track.ChannelsText} kept"
        : $"{Codecs.Friendly(Track.Codec)} {Track.ChannelsText} → AAC {TrackChange.ChannelsName(Channels)} {Kbps} kb/s";
}

public sealed record SubtitlePlan(Track Track, bool Picture, bool ToText);

/// <summary>What Compress does with one file, apart from the video setting (found by the test).</summary>
public sealed class CompressPlan
{
    public required MediaInfo Info { get; init; }
    public required Track Video { get; init; }
    public required string OutputPath { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IReadOnlyList<AudioPlan> Audio { get; init; }
    public required IReadOnlyList<SubtitlePlan> Subtitles { get; init; }
    /// <summary>Subtitle files to put inside; looked up when the file's turn comes.</summary>
    public IReadOnlyList<LooseChange> Merge { get; set; } = [];

    /// <summary>Videos that one test can stand for: the same kind of picture.</summary>
    public string Kind => $"{Codecs.Key(Video.Codec)}/{Video.Width}x{Height * Video.Width / Math.Max(1, Width)}/{Width}/{Video.IsHdr}/{Interlaced}";

    public bool Scales => Width != Video.Width || Height != Video.Height;
    public bool Interlaced => Video.FieldOrder is "tt" or "bb" or "tb" or "bt";
    public double Duration => Info.DurationSeconds;

    /// <summary>The bitrate limit is for 1080p; smaller pictures need less (but not in proportion).</summary>
    public double SizeShare => Math.Clamp(Math.Pow(Width * (double)Height / (1920 * 1080), 0.75), 0.25, 1);

    public long OtherBytes => Audio.Sum(a => a.Copy ? TaskHelpers.Bytes(a.Track, Duration) : (long)(a.Kbps * 125.0 * Duration))
                              + Subtitles.Sum(s => s.Track.Bytes);

    public long EstimateSize(double videoKbps) => (long)(videoKbps * 125 * Duration * 1.003) + OtherBytes;

    /// <summary>The original's video bitrate, worked out from the file size when the file doesn't say, or says what can't be.</summary>
    public double SourceVideoKbps => VideoEncode.SourceKbps(Video, Info);

    public static CompressPlan Make(MediaInfo info, CompressOptions o)
    {
        var video = info.Video.FirstOrDefault() ?? throw new ProbeException("There's no video in this file.");
        if (video.Width <= 0 || video.Height <= 0 || info.DurationSeconds <= 0) throw new ProbeException("The video's size or length can't be read.");
        double scale = Math.Min(1, Math.Min(1920.0 / video.Width, 1080.0 / video.Height));
        // 1088 lines is 1080p with padding, not something to scale.
        if (video.Width <= 1920 && video.Height <= 1088) scale = 1;
        static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
        return new CompressPlan
        {
            Info = info, Video = video, OutputPath = Path.ChangeExtension(info.Path, ".mkv"),
            Width = Even(video.Width * scale), Height = Even(video.Height * scale),
            Audio = PickAudio(info, o), Subtitles = PickSubtitles(info, o),
        };
    }

    private static bool IsCommentary(Track t) => t.Commentary || (t.Name?.Contains("commentary", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>The chosen languages (every track when none of them is there: a film never loses its only sound), one
    /// main track each (the one with most channels) plus commentaries.</summary>
    private static List<AudioPlan> PickAudio(MediaInfo info, CompressOptions o)
    {
        var all = info.Audio.ToList();
        var wanted = all.Where(t => o.AudioLanguages.Contains(Language.Identify(t).Code) && !IsCommentary(t)).ToList();
        var pool = wanted.Count > 0 ? all.Where(t => o.AudioLanguages.Contains(Language.Identify(t).Code)).ToList() : all;
        var main = pool.Where(t => !IsCommentary(t)).GroupBy(t => Language.Identify(t).Code)
            .Select(g => g.OrderByDescending(t => t.Channels).ThenBy(t => t.TypeIndex).First());
        return main.Concat(pool.Where(IsCommentary)).OrderBy(t => t.TypeIndex).Select(t =>
        {
            bool commentary = IsCommentary(t);
            int channels = commentary ? Math.Clamp(t.Channels, 1, 2) : t.Channels >= 8 ? 8 : t.Channels >= 5 ? 6 : t.Channels == 1 ? 1 : 2;
            int kbps = commentary || channels == 1 ? 128 : channels == 8 ? 448 : channels == 6 ? 320 : 256;
            // Already plays in Plex and is about as small: a second lossy encode would only cost quality.
            bool copy = AudioConverterTask.PlexReady.Contains(Codecs.Key(t.Codec)) && t.BitRate > 0 && t.BitRate <= (channels == 8 ? 768_000 : kbps * 1400L);
            return new AudioPlan(t, copy, channels, kbps, commentary);
        }).ToList();
    }

    /// <summary>Text subtitles in the chosen languages; picture ones (PGS, VobSub) only where that language has no text.</summary>
    private static List<SubtitlePlan> PickSubtitles(MediaInfo info, CompressOptions o)
    {
        var wanted = info.Subtitles.Where(t => o.SubtitleLanguages.Contains(Language.Identify(t).Code)).ToList();
        var withText = wanted.Where(t => !PlexRules.IsPicture(t)).Select(t => Language.Identify(t).Code).ToHashSet();
        return wanted.Where(t => !PlexRules.IsPicture(t) || !withText.Contains(Language.Identify(t).Code))
            .Select(t => new SubtitlePlan(t, PlexRules.IsPicture(t), Codecs.Key(t.Codec) is "timed text")).ToList();
    }
}
