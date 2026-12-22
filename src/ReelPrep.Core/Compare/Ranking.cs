namespace ReelPrep.Core.Compare;

/// <summary>One version's place in the result. Score: 100 for the best one, the others by how much of its picture they keep.</summary>
public sealed record Placed(int Index, int Place, double Score, bool BestQuality, bool BestValue);

/// <summary>Who is best, and in what order. Pure.</summary>
public static class Ranking
{
    /// <summary>How far below the best still looks the same to most people.</summary>
    public const double Close = 3;
    /// <summary>A lead in fine detail smaller than this (decibels) says nothing.</summary>
    public const double TooClose = 0.5;

    /// <summary>The version with the most fine detail, and how far it is ahead of the next.</summary>
    public static (int Best, int Second, double Lead) MostDetail(IReadOnlyList<double> detail)
    {
        var order = Enumerable.Range(0, detail.Count).OrderByDescending(i => detail[i]).ToList();
        return (order[0], order[1], detail[order[0]] - detail[order[1]]);
    }

    public static List<Placed> Place(int best, IReadOnlyList<double> against, IReadOnlyList<long> sizes)
    {
        double Score(int i) => i == best ? 100 : Math.Clamp(against[i], 0, 100);
        var order = Enumerable.Range(0, sizes.Count).OrderByDescending(i => i == best).ThenByDescending(Score).ToList();
        // The smallest file that still looks very close to the best one.
        int value = order.Where(i => Score(i) >= 100 - Close).MinBy(i => sizes[i]);
        return [.. order.Select((i, n) => new Placed(i, n + 1, Score(i), i == best, i == value))];
    }
}
