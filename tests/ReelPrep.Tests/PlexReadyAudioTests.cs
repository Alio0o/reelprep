using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Tests;

/// <summary>Smart Plex keeps what every Plex player plays directly (AAC, AC3, E-AC3, MP3) and converts the rest.</summary>
public sealed class PlexReadyAudioTests
{
    private static FilePlan Plan(string codec, int channels, long bitRate, AudioMode mode = AudioMode.SmartPlex) =>
        new AudioConverterTask().Plan(new MediaInfo
        {
            Path = @"C:\v\Film (2020).mkv", Container = "Matroska", DurationSeconds = 6000, Size = 4_000_000_000,
            Tracks =
            [
                new() { Id = 0, Number = 1, TypeIndex = 0, Type = TrackType.Video, Codec = "hevc", Language = "und" },
                new() { Id = 1, Number = 2, TypeIndex = 0, Type = TrackType.Audio, Codec = codec, Channels = channels, BitRate = bitRate, Language = "eng" },
            ],
        }, new AudioOptions { Mode = mode });

    [Theory]
    [InlineData("aac", 6, 384_000)]   // AAC 5.1: was converted to AC3
    [InlineData("aac", 2, 320_000)]   // AAC stereo above 256k: was encoded again
    [InlineData("aac", 8, 0)]
    [InlineData("ac3", 6, 448_000)]
    [InlineData("eac3", 6, 768_000)]  // was converted to AC3 640k
    [InlineData("mp3", 2, 320_000)]
    public void Plays_in_Plex_so_it_is_left_alone(string codec, int channels, long bitRate)
    {
        var p = Plan(codec, channels, bitRate);
        Assert.Equal(FileAction.NoChange, p.Action);
        Assert.Contains("plays directly in Plex", p.Tracks[1].Why);
    }

    [Theory]
    [InlineData("opus", 2, "aac")]
    [InlineData("opus", 6, "ac3")]
    [InlineData("vorbis", 2, "aac")]
    [InlineData("dts", 6, "ac3")]
    [InlineData("truehd", 8, "aac")]
    [InlineData("flac", 2, "aac")]
    public void Other_formats_are_converted(string codec, int channels, string target)
    {
        var p = Plan(codec, channels, 0);
        Assert.Equal(FileAction.Rewrite, p.Action);
        Assert.Equal(target, p.Tracks[1].TargetCodec);
    }

    [Fact]
    public void Picking_a_format_yourself_still_converts_to_it()
    {
        Assert.Equal(FileAction.Rewrite, Plan("aac", 6, 384_000, AudioMode.Ac3Surround).Action);
        Assert.Equal(FileAction.Rewrite, Plan("ac3", 6, 448_000, AudioMode.AacStereo).Action);
    }
}
