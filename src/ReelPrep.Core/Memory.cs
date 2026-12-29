namespace ReelPrep.Core;

/// <summary>Gives memory back to Windows after heavy work. On a PC with plenty, .NET otherwise keeps what loading or analyzing a library left behind.</summary>
public static class Memory
{
    private static int _asked;

    /// <summary>In a few seconds, off the screen's thread; asking again meanwhile puts it off.</summary>
    public static void GiveBackSoon()
    {
        int mine = Interlocked.Increment(ref _asked);
        _ = Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ =>
        {
            if (mine == Volatile.Read(ref _asked)) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }, TaskScheduler.Default);
    }
}
