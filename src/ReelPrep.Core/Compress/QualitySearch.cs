namespace ReelPrep.Core.Compress;

/// <summary>
/// Picks the next quality setting to try from the ones measured so far, and the best at the end: the smallest file that
/// reaches the wanted score, or the best score within the bitrate limit (very grainy films). Pure.
/// </summary>
public static class QualitySearch
{
    public const double Lowest = 16, Highest = 44;
    public const int MostTrials = 4;
    private const double CloseEnough = 0.35;

    /// <summary>The setting to measure next, or null when the search is done.</summary>
    public static double? Next(PresetGoal goal, IReadOnlyList<Trial> trials)
    {
        if (trials.Count == 0) return goal.StartQuality;
        if (trials.Count >= MostTrials) return null;
        var last = trials[^1];
        double q = last.Setting.Quality, next;
        if (last.VideoKbps > goal.CapKbps * 1.03 && last.Score <= goal.Score + CloseEnough)
            next = q + Math.Log(last.VideoKbps / goal.CapKbps) / 0.13;   // each step up takes about 13 % off the bitrate
        else if (Math.Abs(last.Score - goal.Score) <= CloseEnough) return null;
        else
        {
            if (last.Score < goal.Score && last.VideoKbps >= goal.CapKbps * 0.93) return null; // as good as the limit allows
            next = q + (last.Score - goal.Score) / Slope(trials);
            // Going down in quality number costs bitrate: don't aim past the limit.
            if (next < q) next = Math.Max(next, q - Math.Log(goal.CapKbps / last.VideoKbps) / 0.13);
        }
        next = Math.Round(Math.Clamp(next, Math.Max(Lowest, q - 8), Math.Min(Highest, q + 8)), 1);
        return trials.Any(t => Math.Abs(t.Setting.Quality - next) < 0.25) ? null : next;
    }

    /// <summary>Score lost per step, from the two nearest trials (or a typical value).</summary>
    private static double Slope(IReadOnlyList<Trial> trials)
    {
        if (trials.Count < 2) return 0.55;
        var last = trials[^1];
        var near = trials.Take(trials.Count - 1).OrderBy(t => Math.Abs(t.Setting.Quality - last.Setting.Quality)).First();
        double dq = near.Setting.Quality - last.Setting.Quality;
        return Math.Abs(dq) < 0.2 ? 0.55 : Math.Clamp((last.Score - near.Score) / dq, 0.15, 2.5);
    }

    public static Trial Best(PresetGoal goal, IReadOnlyList<Trial> trials)
    {
        var within = trials.Where(t => t.VideoKbps <= goal.CapKbps * 1.05).ToList();
        if (within.Count == 0) return trials.MinBy(t => t.VideoKbps)!;
        return within.Where(t => t.Score >= goal.Score - CloseEnough).MinBy(t => t.VideoKbps) ?? within.MaxBy(t => t.Score)!;
    }
}
