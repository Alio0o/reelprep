using ReelPrep.Core;

namespace ReelPrep.App.Services;

/// <summary>
/// One shared network search for all folder pickers: started when a picker opens, its results reused for a minute,
/// so the left and right sides (and reopening the window) don't each wait for the network again.
/// </summary>
public static class NetworkBrowser
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    private static readonly object Gate = new();
    private static readonly List<NetworkDevice> Found = [];
    private static readonly List<(Action<NetworkDevice> OnFound, Action OnDone)> Waiting = [];
    private static bool _searching;
    private static DateTime _finishedAt = DateTime.MinValue;

    /// <summary>Off for screenshots and tests, so they never show or wait for the real network.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>
    /// Reports devices to <paramref name="onFound"/> (already-found ones straight away), then calls
    /// <paramref name="onDone"/>. Callbacks may come from background threads. <paramref name="again"/> forces a new search.
    /// </summary>
    public static void Search(Action<NetworkDevice> onFound, Action onDone, bool again = false)
    {
        if (!Enabled)
        {
            onDone();
            return;
        }
        List<NetworkDevice> known;
        bool done;
        lock (Gate)
        {
            done = !_searching && !again && DateTime.UtcNow - _finishedAt < Fresh;
            if (!_searching && !done)
            {
                Found.Clear();
                _searching = true;
                _ = Task.Run(RunAsync);
            }
            known = [.. Found];
            if (!done) Waiting.Add((onFound, onDone));
        }
        foreach (var d in known) onFound(d);
        if (done) onDone();
    }

    private static async Task RunAsync()
    {
        try
        {
            await NetworkDiscovery.DiscoverAsync(d =>
            {
                List<(Action<NetworkDevice> OnFound, Action OnDone)> waiting;
                lock (Gate)
                {
                    Found.Add(d);
                    waiting = [.. Waiting];
                }
                foreach (var w in waiting) w.OnFound(d);
            }, TimeSpan.FromSeconds(3));
        }
        catch (Exception) { /* nothing found is shown as such */ }
        finally
        {
            List<(Action<NetworkDevice> OnFound, Action OnDone)> waiting;
            lock (Gate)
            {
                _searching = false;
                _finishedAt = DateTime.UtcNow;
                waiting = [.. Waiting];
                Waiting.Clear();
            }
            foreach (var w in waiting) w.OnDone();
        }
    }
}
