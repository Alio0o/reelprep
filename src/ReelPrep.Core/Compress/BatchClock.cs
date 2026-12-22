namespace ReelPrep.Core.Compress;

/// <summary>
/// How long a batch still takes. Learns from the videos already done and the one being converted: each counts by its
/// amount of picture (length × size), so a long film weighs more than a short episode.
/// </summary>
public sealed class BatchClock(IReadOnlyList<BatchClock.Job> jobs, Func<DateTime>? clock = null)
{
    /// <param name="Work">Its amount of picture, in any unit.</param>
    /// <param name="Tested">It gets a quality test of its own first.</param>
    public sealed record Job(double Work, bool Tested);

    /// <summary>Below this the pace of the first video says nothing yet.</summary>
    private const double Percent = 3, Seconds = 15;
    /// <summary>A quality test, until one has been timed.</summary>
    private const double UsualTest = 60;

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.Now);
    private int _current = -1;
    private bool _compressing;
    private double _percent, _testTime, _doneTime, _doneWork;
    private int _tests;
    private DateTime _since;

    /// <summary>The next video starts, with its test or straight away.</summary>
    public void Next() { _current++; _compressing = false; _percent = 0; _since = _now(); }

    /// <summary>The test (if any) is over and the whole video is being converted.</summary>
    public void Compressing()
    {
        if (jobs[_current].Tested) { _testTime += Elapsed; _tests++; }
        _compressing = true;
        _percent = 0;
        _since = _now();
    }

    public void Progress(double percent) { if (_compressing) _percent = percent; }

    /// <summary>The current video is converted and in place. One that was skipped or failed doesn't count.</summary>
    public void Converted() { _doneTime += Elapsed; _doneWork += jobs[_current].Work; _compressing = false; }

    private double Elapsed => (_now() - _since).TotalSeconds;

    /// <summary>The time left for the whole batch, or null while there's nothing to go by.</summary>
    public TimeSpan? Left()
    {
        if (_current < 0) return null;
        var now = jobs[_current];
        double elapsed = Elapsed;
        double? own = _compressing && _percent >= Percent && elapsed >= Seconds ? elapsed * 100 / _percent / now.Work : null;
        if ((_doneWork > 0 ? _doneTime / _doneWork : own) is not { } pace) return null;

        double test = _tests > 0 ? _testTime / _tests : UsualTest;
        // The current one: by its own pace once it has shown one, by the others' until then.
        double left = _compressing ? Math.Max(0, (own ?? pace) * now.Work - elapsed)
            : pace * now.Work + (now.Tested ? Math.Max(0, test - elapsed) : 0);
        foreach (var j in jobs.Skip(_current + 1)) left += pace * j.Work + (j.Tested ? test : 0);
        return TimeSpan.FromSeconds(left);
    }

    /// <summary>"Video 5 of 10 · about 48 min left · ends around 23:40".</summary>
    public string Describe()
    {
        var where = jobs.Count > 1 ? $"Video {_current + 1} of {jobs.Count} · " : "";
        if (Left() is not { } left) return where + "working out the time left…";
        // To five minutes when it's far away: it isn't more exact than that.
        double step = left.TotalMinutes > 30 ? 5 : 1, minutes = Math.Max(1, Math.Ceiling(left.TotalMinutes / step) * step);
        var span = left.TotalMinutes < 1 ? "under a minute" : minutes < 60 ? $"about {minutes:0} min"
            : $"about {Math.Floor(minutes / 60):0} h" + (minutes % 60 > 0 ? $" {minutes % 60:0} min" : "");
        var now = _now();
        var end = now + left;
        end = new DateTime((long)Math.Round(end.Ticks / (step * TimeSpan.TicksPerMinute)) * (long)(step * TimeSpan.TicksPerMinute));
        int days = (end.Date - now.Date).Days;
        return $"{where}{span} left · ends around {end:t}" + (days == 1 ? " tomorrow" : days > 1 ? $" on {end:dddd}" : "");
    }
}
