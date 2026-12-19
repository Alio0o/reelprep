using System.Globalization;
using System.Text;
using ReelPrep.Core.Tasks;

namespace ReelPrep.Core.Run;

/// <summary>
/// The files a run leaves in %LOCALAPPDATA%\ReelPrep\runs\&lt;date time&gt; &lt;task&gt;\ (not in the library, where Plex would
/// scan them): summary.csv, verified.txt, failed.txt, commands.log and tool-output.log, written as the run goes.
/// </summary>
public sealed class RunReport : IDisposable
{
    private readonly StreamWriter _csv, _commands, _output, _verified, _failed;
    private readonly object _gate = new();

    public string Dir { get; }

    public RunReport(string taskName, string root, string settings, DateTime start)
    {
        // Two runs started in the same second (a quick run after one with nothing to do) get folders of their own,
        // rather than the second overwriting the first's report or failing on its open files.
        var name = $"{start:yyyy-MM-dd HHmmss} {taskName}";
        Dir = Path.Join(Paths.DataDir, "runs", name);
        for (int n = 2; Directory.Exists(Dir); n++) Dir = Path.Join(Paths.DataDir, "runs", $"{name} ({n})");
        Directory.CreateDirectory(Dir);
        _csv = Open("summary.csv", bom: true);
        _commands = Open("commands.log");
        _output = Open("tool-output.log");
        _verified = Open("verified.txt");
        _failed = Open("failed.txt");
        _csv.WriteLine("Status,File,Action,Output,Before,After,SizeBefore,SizeAfter,Notes");
        var head = $"ReelPrep {taskName} — {start:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}Folder: {root}{Environment.NewLine}{settings}{Environment.NewLine}";
        _commands.WriteLine(head);
        _output.WriteLine(head);
    }

    private StreamWriter Open(string name, bool bom = false) =>
        new(Path.Join(Dir, name), append: false, new UTF8Encoding(bom)) { AutoFlush = true };

    public void Command(string file, string commandLine)
    {
        lock (_gate)
        {
            _commands.WriteLine($"----- {file} -----");
            _commands.WriteLine(commandLine);
            _commands.WriteLine();
        }
    }

    public void ToolOutput(string file, string text)
    {
        if (text.Length == 0) return;
        lock (_gate)
        {
            _output.WriteLine($"================ {file} ================");
            _output.WriteLine(text);
            _output.WriteLine();
        }
    }

    public void Row(string status, string file, FilePlan plan, string output, long sizeAfter, string notes)
    {
        var tracks = plan.IsChain ? plan.Stages.FirstOrDefault(s => s.Tracks.Count > 0)?.Tracks ?? [] : plan.Tracks;
        var before = string.Join(" | ", tracks.Where(t => t.Track.Type != Media.TrackType.Video).Select(t => t.Track.Describe()));
        var after = string.Join(" | ", plan.Changes());
        lock (_gate)
        {
            _csv.WriteLine(string.Join(",", new[]
            {
                status, file, plan.Action.ToString(), output, before, after,
                plan.Size.ToString(CultureInfo.InvariantCulture), sizeAfter.ToString(CultureInfo.InvariantCulture), notes,
            }.Select(Csv)));
            if (status is "OK" or "EDITED") _verified.WriteLine(output);
            if (status == "FAILED") _failed.WriteLine($"{file} -- {notes}");
        }
    }

    private static string Csv(string s) => "\"" + s.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";

    public void Dispose()
    {
        foreach (var w in new[] { _csv, _commands, _output, _verified, _failed }) w.Dispose();
    }
}
