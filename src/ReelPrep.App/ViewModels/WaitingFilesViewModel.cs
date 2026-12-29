using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.App.Services;
using ReelPrep.Core;
using ReelPrep.Core.Run;

namespace ReelPrep.App.ViewModels;

/// <summary>
/// Finished files that couldn't take their original's place yet, usually because it was playing. Tried again by
/// itself: after every video of a batch, every half minute while ReelPrep is open, and when it opens.
/// </summary>
public sealed partial class WaitingFilesViewModel(MainWindowViewModel main) : ObservableObject
{
    private readonly List<(string Root, FinishedFile File)> _files = [];
    private readonly SemaphoreSlim _one = new(1, 1);
    private DispatcherTimer? _timer;
    private string _why = "";

    /// <summary>A waiting file got its place: the file, where the original went (null: deleted), and the new size.</summary>
    public event Action<string, FinishedFile, string?, long>? Replaced;

    public bool HasAny => _files.Count > 0;
    public string Text => _files.Count == 0 ? "" :
        (_files.Count == 1 ? $"{_files[0].File.Name} is finished and safe, but not in place yet. " : $"{_files.Count} finished videos are safe, but not in place yet. ")
        + _why + " ReelPrep keeps trying, also after a restart.";

    public bool Has(string original) => _files.Any(f => Paths.Cmp.Equals(f.File.Original, original) || Paths.Cmp.Equals(f.File.Original, Workspace.For(Path.GetDirectoryName(original) ?? original).Resolve(original)));

    /// <summary>A file was just put aside under <paramref name="root"/>.</summary>
    public async Task AddAsync(string root)
    {
        if (!main.Settings.FinishedRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) { main.Settings.FinishedRoots.Add(root); main.Settings.Save(); }
        await RefreshAsync(replace: false);
    }

    /// <summary>Looks for waiting files, and puts in place the ones that can be.</summary>
    public async Task RefreshAsync(bool replace = true)
    {
        var roots = main.Settings.FinishedRoots.ToList();
        if (roots.Count == 0) return;
        await _one.WaitAsync();
        try
        {
            var left = new List<(string, FinishedFile)>();
            var done = new List<(string Root, FinishedFile File, string? Kept, long Size)>();
            var empty = new List<string>();
            string? why = null;
            await Task.Run(() =>
            {
                foreach (var root in roots)
                {
                    try
                    {
                        // A drive or NAS that can't be reached now: its files are still there.
                        if (!Directory.Exists(root)) { left.AddRange(_files.Where(f => f.Root == root)); why ??= $"{root} can't be reached."; continue; }
                        var files = Finished.List(root);
                        if (replace && files.Any(f => !File.Exists(f.Original))) { SafeReplace.Recover(root); files = Finished.List(root); }
                        if (files.Count == 0) { empty.Add(root); continue; }
                        foreach (var f in files)
                        {
                            if (!replace) { left.Add((root, f)); continue; }
                            try
                            {
                                long size = new FileInfo(f.File).Length;
                                done.Add((root, f, Finished.Try(root, f, DateTime.Now), size));
                            }
                            catch (NotReplacedYetException ex) { left.Add((root, f)); why ??= ex.Message; }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add((root, f)); why ??= ex.Message; }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.AddRange(_files.Where(f => f.Root == root)); why ??= ex.Message; }
                }
            });
            _files.Clear();
            _files.AddRange(left);
            _why = why ?? (_why.Length > 0 ? _why : "The original is in use, for example because it's playing.");
            if (empty.Count > 0) { main.Settings.FinishedRoots.RemoveAll(empty.Contains); main.Settings.Save(); }
            foreach (var d in done)
            {
                if (d.Kept != null) main.KeptAt(d.Root);
                Replaced?.Invoke(d.Root, d.File, d.Kept, d.Size);
            }
        }
        finally { _one.Release(); }
        Changed();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(Text));
        if (_files.Count == 0) { _timer?.Stop(); _why = ""; return; }
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += async (_, _) => { if (_one.CurrentCount > 0) await RefreshAsync(); };
        }
        _timer.Start();
    }

    [RelayCommand]
    private Task TryNow() => RefreshAsync();

    [RelayCommand]
    private void Show()
    {
        if (_files.Count > 0) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_files[0].File.File}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private async Task Discard()
    {
        var files = _files.ToList();
        if (files.Count == 0) return;
        if (main.ConfirmDialog != null && !await main.ConfirmDialog($"Throw away {Format.Plural(files.Count, "finished video")}?",
                string.Join("\n", files.Take(8).Select(f => "• " + f.File.Name)) + (files.Count > 8 ? $"\n• and {files.Count - 8} more" : "")
                + "\n\nThe new files are deleted and the originals stay as they are. You'd have to convert them again.", "Throw away")) return;
        await _one.WaitAsync();
        try { await Task.Run(() => { foreach (var f in files) try { Finished.Discard(f.File); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }); }
        finally { _one.Release(); }
        await RefreshAsync(replace: false);
        Discarded?.Invoke();
    }

    public event Action? Discarded;
}
