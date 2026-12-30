namespace ReelPrep.Core.Compress;

/// <summary>
/// Picks the next quality setting to try from the ones measured so far, and the best at the end: the one that lands on the
/// wanted score, or the best score within the bitrate limit (very grainy films). Pure.
/// Once a trial is near the score, the last small step is worked out instead of measured: over a step or so, score and
/// bitrate change evenly.
/// </summary>
public static class QualitySearch
{
    public const double Lowest = 16, Highest = 44;
    public const int MostTrials = 4;
    /// <summary>What one step does in a typical film: points of score lost, and the share taken off the bitrate.</summary>
    private const double ScorePerStep = 0.42, BitratePerStep = 0.105;
    /// <summary>How near the score a trial must be for the rest to be worked out. Tighter for the high presets, where a little score is a lot of bitrate.</summary>
    private static double Near(PresetGoal goal) => goal.Slack * 1.7;

    /// <summary>The setting to measure next, or null when the search is done.</summary>
    public static double? Next(PresetGoal goal, IReadOnlyList<Trial> trials)
    {
        if (trials.Count == 0) return goal.StartQuality;
        if (trials.Count >= MostTrials || AtLimit(goal, trials) != null) return null;
        var last = trials[^1];
        double q = last.Setting.Quality, next;
        if (last.VideoKbps > goal.CapKbps * 1.03 && last.Score <= goal.Score + goal.Slack)
            next = q + Math.Log(last.VideoKbps / goal.CapKbps) / 0.13;   // each step up takes about 13 % off the bitrate
        else if (Math.Abs(last.Score - goal.Score) <= Near(goal)) return null;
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

    /// <summary>
    /// The setting that just keeps to the bitrate limit, worked out from two trials close on either side of it: bitrate and score run
    /// evenly between them, so a third trial there would tell nothing new. Null when the limit isn't what decides, or they're too far apart.
    /// </summary>
    private static Trial? AtLimit(PresetGoal goal, IReadOnlyList<Trial> trials)
    {
        if (trials.Count < 2) return null;
        var over = trials[^1];
        if (over.VideoKbps <= goal.CapKbps * 1.03 || over.Score > goal.Score + goal.Slack) return null;
        var under = trials.Where(t => t.VideoKbps <= goal.CapKbps && t.Score < goal.Score && t.Setting.Quality > over.Setting.Quality).MaxBy(t => t.VideoKbps);
        if (under == null || under.Setting.Quality - over.Setting.Quality > 3) return null;
        double share = Math.Log(goal.CapKbps / under.VideoKbps) / Math.Log(over.VideoKbps / under.VideoKbps);
        double quality = Math.Ceiling((under.Setting.Quality + (over.Setting.Quality - under.Setting.Quality) * share) * 10 - 1e-6) / 10;
        share = (under.Setting.Quality - quality) / (under.Setting.Quality - over.Setting.Quality);
        return new Trial(new(quality), under.VideoKbps * Math.Pow(over.VideoKbps / under.VideoKbps, share),
            under.Score + (over.Score - under.Score) * share, under.Low + (over.Low - under.Low) * share);
    }

    /// <summary>Score lost per step, from the two nearest trials (or a typical value).</summary>
    private static double Slope(IReadOnlyList<Trial> trials)
    {
        if (trials.Count < 2) return ScorePerStep;
        var last = trials[^1];
        var near = trials.Take(trials.Count - 1).OrderBy(t => Math.Abs(t.Setting.Quality - last.Setting.Quality)).First();
        double dq = near.Setting.Quality - last.Setting.Quality;
        return Math.Abs(dq) < 0.2 ? ScorePerStep : Math.Clamp((last.Score - near.Score) / dq, 0.15, 2.5);
    }

    public static Trial Best(PresetGoal goal, IReadOnlyList<Trial> trials)
    {
        if (AtLimit(goal, trials) is { } limit) return limit;
        if (trials[^1] is var last && Math.Abs(last.Score - goal.Score) <= Near(goal) && LandOn(goal, trials) is var landed && landed.VideoKbps <= goal.CapKbps * 1.05) return landed;
        var within = trials.Where(t => t.VideoKbps <= goal.CapKbps * 1.05).ToList();
        if (within.Count == 0) return trials.MinBy(t => t.VideoKbps)!;
        return within.Where(t => t.Score >= goal.Score - goal.Slack).MinBy(t => t.VideoKbps) ?? within.MaxBy(t => t.Score)!;
    }

    /// <summary>The last trial moved the small step that is left to the wanted score.</summary>
    private static Trial LandOn(PresetGoal goal, IReadOnlyList<Trial> trials)
    {
        var last = trials[^1];
        double q = Math.Round(Math.Clamp(last.Setting.Quality + (last.Score - goal.Score) / Math.Max(0.3, Slope(trials)), Lowest, Highest), 1), step = q - last.Setting.Quality;
        if (Math.Abs(step) < 0.15) return last;
        return new Trial(new(q), last.VideoKbps * Math.Exp(-BitratePerStep * step), goal.Score, last.Low + (goal.Score - last.Score) * 2);
    }
}
