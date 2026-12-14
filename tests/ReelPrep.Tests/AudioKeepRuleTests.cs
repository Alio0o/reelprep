using ReelPrep.Core.Media;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Tests;

/// <summary>
/// Which audio the light cleaner keeps. Other audio is only removed when the file has audio in one of the chosen
/// languages; a file without any (an anime special with only Japanese, a Hindi-only film) keeps all its audio.
/// </summary>
public class AudioKeepRuleTests
{
    private static MediaInfo File(params string[] audioLanguages)
    {
        var tracks = new List<Track> { new() { Id = 0, Type = TrackType.Video, TypeIndex = 0, Codec = "HEVC" } };
        for (int i = 0; i < audioLanguages.Length; i++)
            tracks.Add(new Track { Id = i + 1, Type = TrackType.Audio, TypeIndex = i, Codec = "AAC", Channels = 2, Language = audioLanguages[i] });
        tracks.Add(new Track { Id = 99, Type = TrackType.Subtitle, TypeIndex = 0, Codec = "SubStationAlpha", Language = "eng" });
        return new MediaInfo { Path = @"C:\v\Show - S00E01.mkv", Container = "Matroska", DurationSeconds = 1400, Size = 1_000_000, Tracks = tracks };
    }

    /// <summary>The languages of the audio kept, in file order.</summary>
    private static string[] Kept(MediaInfo info, params string[] chosen)
    {
        var plan = new LightCleanerTask().Plan(info, new CleanerOptions { AudioLanguages = [.. chosen] });
        return plan.Tracks.Count == 0
            ? info.Audio.Select(t => t.Language).ToArray() // nothing to change: every track stays
            : plan.Tracks.Where(c => c.Track.Type == TrackType.Audio && c.Action != TrackAction.Drop).Select(c => c.Track.Language).ToArray();
    }

    [Theory]
    // Only one track, not English: it stays.
    [InlineData("jpn", "eng", "jpn")]
    [InlineData("hin", "eng", "hin")]
    // Several tracks, none English: all stay.
    [InlineData("jpn,fre", "eng", "jpn,fre")]
    // English is there: only English stays.
    [InlineData("jpn,eng", "eng", "eng")]
    [InlineData("eng,hin,tam,fre", "eng", "eng")]
    // English and Hindi chosen: both stay, the rest goes.
    [InlineData("jpn,hin,eng", "eng,hin", "hin,eng")]
    [InlineData("eng,hin,tam,fre", "eng,hin", "eng,hin")]
    // English and Hindi chosen, only Japanese in the file: it stays.
    [InlineData("jpn", "eng,hin", "jpn")]
    // English and Hindi chosen, Hindi and Japanese in the file: Hindi is one of yours, so Japanese goes.
    [InlineData("jpn,hin", "eng,hin", "hin")]
    public void Other_audio_goes_only_when_a_chosen_language_is_there(string inFile, string chosen, string kept)
    {
        Assert.Equal(kept.Split(','), Kept(File(inFile.Split(',')), chosen.Split(',')));
    }

    [Theory]
    [InlineData("jpn")] [InlineData("hin")] [InlineData("fre")] [InlineData("spa")] [InlineData("kor")] [InlineData("tam")]
    [InlineData("ger")] [InlineData("und")] [InlineData("eng")]
    public void A_single_audio_track_is_never_removed(string language)
    {
        foreach (var chosen in new[] { new[] { "eng" }, new[] { "eng", "hin" }, new[] { "tel" } })
        {
            var info = File(language);
            Assert.Equal([language], Kept(info, chosen));
            // Not even by hand: Remove isn't offered, and a Remove sent anyway is ignored.
            var plan = new LightCleanerTask().Plan(info, new CleanerOptions { AudioLanguages = [.. chosen] }, new Dictionary<int, TrackAction> { [1] = TrackAction.Drop });
            var audio = plan.Tracks.SingleOrDefault(c => c.Track.Type == TrackType.Audio);
            if (audio != null)
            {
                Assert.Equal(TrackAction.Keep, audio.Action);
                Assert.DoesNotContain(TrackAction.Drop, audio.Choices);
            }
        }
    }

    [Fact]
    public void Removing_every_audio_track_by_hand_is_ignored()
    {
        var plan = new LightCleanerTask().Plan(File("jpn", "eng"), new CleanerOptions(),
            new Dictionary<int, TrackAction> { [1] = TrackAction.Drop, [2] = TrackAction.Drop });
        var kept = plan.Tracks.Where(c => c.Track.Type == TrackType.Audio && c.Action != TrackAction.Drop).Select(c => c.Track.Language);
        Assert.Equal(["eng"], kept);
    }

    [Fact]
    public void A_file_without_the_chosen_language_says_why_it_keeps_its_audio()
    {
        var plan = new LightCleanerTask().Plan(File("jpn"), new CleanerOptions());
        var audio = plan.Tracks.SingleOrDefault(c => c.Track.Type == TrackType.Audio);
        if (audio != null)
        {
            Assert.Equal(TrackAction.Keep, audio.Action);
            Assert.Contains("The only audio in this file (Japanese), so it's always kept", audio.Why);
        }
        var two = new LightCleanerTask().Plan(File("jpn", "fre"), new CleanerOptions());
        Assert.All(two.Tracks.Where(c => c.Track.Type == TrackType.Audio), c => Assert.Contains("No English audio in this file, so all audio is kept", c.Why));
    }
}
