using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReelPrep.Core.Run;

namespace ReelPrep.App.ViewModels;

public sealed partial class KeptRow(KeptOriginal kept) : ObservableObject
{
    public KeptOriginal Kept { get; } = kept;
    public string Name => Kept.Name;
    public string Where => Path.GetDirectoryName(Kept.RelPath) is { Length: > 0 } d ? d : "(top folder)";
    public string Day => Kept.Day.ToString("MMM dd");
    public string Size => Format.Size(Kept.Size);
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>Originals kept after their files were replaced: put one back, or delete them (all at once is the usual).</summary>
public sealed partial class KeptOriginalsViewModel : ObservableObject
{
    private readonly List<string> _roots;
    private readonly Func<string, string, string, Task<bool>>? _confirm;

    public KeptOriginalsViewModel(List<string> roots, Func<string, string, string, Task<bool>>? confirm, int keepDays)
    {
        _roots = roots;
        _confirm = confirm;
        KeepDays = keepDays;
        Message = "";
        Load();
    }

    public int KeepDays { get; }
    public ObservableCollection<KeptRow> Rows { get; } = [];
    [ObservableProperty] public partial string Message { get; set; }

    public string TotalText => Rows.Count == 0 ? "No kept originals." : $"{Format.Plural(Rows.Count, "original")} · {Format.Size(Rows.Sum(r => r.Kept.Size))}";
    public bool HasRows => Rows.Count > 0;

    /// <summary>The "Tick all" box: ticked, clear, or in between (null) when only some are.</summary>
    public bool? AllChecked
    {
        get { int n = Rows.Count(r => r.IsChecked); return n == 0 ? false : n == Rows.Count ? true : null; }
        set { foreach (var r in Rows) r.IsChecked = value == true; }
    }
    public string RetentionText => $"Kept originals are deleted automatically after {KeepDays} days.";

    private void Load()
    {
        Rows.Clear();
        foreach (var root in _roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var k in Originals.List(root))
                {
                    var row = new KeptRow(k);
                    row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(KeptRow.IsChecked)) OnPropertyChanged(nameof(AllChecked)); };
                    Rows.Add(row);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = $"Couldn't read {root}: {ex.Message}"; }
        }
        OnPropertyChanged(nameof(TotalText));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(AllChecked));
    }

    [RelayCommand]
    private async Task DeleteAll()
    {
        if (Rows.Count == 0) return;
        if (_confirm != null && !await _confirm("Delete all kept originals?",
                $"{TotalText} will be deleted for good. The new files stay where they are. This can't be undone.", "Delete all")) return;
        int n = 0;
        foreach (var root in _roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { n += Originals.Delete(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = ex.Message; }
        }
        Load();
        Message = $"Deleted {Format.Plural(n, "original")}.";
    }

    [RelayCommand]
    private async Task DeleteSelected()
    {
        var picked = Rows.Where(r => r.IsChecked).ToList();
        if (picked.Count == 0) return;
        if (_confirm != null && !await _confirm($"Delete {Format.Plural(picked.Count, "original")}?", "They are deleted for good. This can't be undone.", "Delete")) return;
        foreach (var r in picked)
        {
            try { Originals.Delete(r.Kept); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = ex.Message; }
        }
        Load();
    }

    [RelayCommand]
    private void RestoreSelected()
    {
        var picked = Rows.Where(r => r.IsChecked).ToList();
        int n = 0;
        foreach (var r in picked)
        {
            try
            {
                Originals.Restore(r.Kept, DateTime.Now);
                n++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = ex.Message; }
        }
        Load();
        if (n > 0) Message = $"Put back {Format.Plural(n, "original")}. The files that had replaced them are now in the kept originals instead.";
    }
}
