namespace ReelPrep.Core.Tasks;

/// <summary>
/// Every task, in the order they run when one takes others along: converting comes before cleaning, so the cleaner
/// labels what the converters leave. A task can take along any task listed after it ("Then run the light cleaner"
/// in the audio converter); a video converter added later goes first and can take along both.
/// </summary>
public static class TaskCatalog
{
    public static IReadOnlyList<IMediaTask> All { get; } = [new PlexCheckTask(), new AudioConverterTask(), new LightCleanerTask()];

    public static int Rank(IMediaTask task)
    {
        for (int i = 0; i < All.Count; i++)
            if (All[i].Id == task.Id) return i;
        return -1;
    }

    /// <summary>The tasks <paramref name="task"/> can take along, in the order they'd run after it.</summary>
    public static IReadOnlyList<IMediaTask> AddOnsFor(IMediaTask task) =>
        Rank(task) is var r && r < 0 ? [] : All.Skip(r + 1).ToList();
}
