using ReelPrep.Core.Compress;

namespace ReelPrep.Tests;

public class BatchClockTests
{
    private DateTime _now = new(2026, 12, 22, 20, 0, 0);
    private void Wait(double seconds) => _now = _now.AddSeconds(seconds);
    private BatchClock Clock(params BatchClock.Job[] jobs) => new(jobs, () => _now);

    [Fact]
    public void Learns_from_the_first_video_then_from_the_finished_ones()
    {
        var c = Clock(new(100, true), new(100, false), new(200, false));
        c.Next();
        Assert.Null(c.Left());
        Assert.Equal("Video 1 of 3 · working out the time left…", c.Describe());
        Wait(60);
        c.Compressing();
        Wait(5);
        c.Progress(1);
        Assert.Null(c.Left()); // too early to say
        Wait(55);
        c.Progress(10); // 1 minute for a tenth: 10 minutes per 100
        Assert.Equal(9 + 10 + 20, c.Left()!.Value.TotalMinutes, 3);
        Wait(540 - 60 + 60); // done in 10 minutes
        c.Converted();
        c.Next();
        c.Compressing();
        Assert.Equal(10 + 20, c.Left()!.Value.TotalMinutes, 3);
        Wait(300);
        c.Progress(60); // faster than the first: its own pace counts for itself, the first's for the last
        Assert.Equal(5 / 0.6 - 5 + 20, c.Left()!.Value.TotalMinutes, 3);
    }

    [Fact]
    public void Counts_the_tests_still_to_come_and_no_time_for_a_skipped_video()
    {
        var c = Clock(new(100, true), new(100, true), new(100, true));
        c.Next();
        Wait(30);
        c.Compressing();
        Wait(600);
        c.Converted();
        c.Next();
        Wait(10); // testing
        Assert.Equal(20 + 600 + 30 + 600, c.Left()!.Value.TotalSeconds, 3);
        c.Next(); // it was skipped
        Assert.Equal(30 + 600, c.Left()!.Value.TotalSeconds, 3);
    }

    [Theory]
    [InlineData(600, "about 10 min left", 20, 20, "")]
    [InlineData(3600, "about 1 h left", 22, 0, "")]
    [InlineData(9000, "about 2 h 30 min left", 25, 0, " tomorrow")]
    public void Says_when_it_ends(int each, string left, int hour, int minute, string day)
    {
        var c = Clock(new(1, false), new(1, false));
        c.Next();
        c.Compressing();
        Wait(each);
        c.Converted();
        c.Next();
        c.Compressing();
        Assert.Equal($"Video 2 of 2 · {left} · ends around {new DateTime(2026, 12, 22).AddHours(hour).AddMinutes(minute):t}{day}", c.Describe());
    }

    [Fact]
    public void One_video_has_no_count()
    {
        var c = Clock(new BatchClock.Job(1, false));
        c.Next();
        Assert.Equal("working out the time left…", c.Describe());
    }
}
