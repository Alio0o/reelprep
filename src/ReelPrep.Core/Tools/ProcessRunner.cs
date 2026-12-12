using System.Diagnostics;
using System.Text;

namespace ReelPrep.Core.Tools;

public sealed record ProcessResult(int ExitCode, string Output, string Errors)
{
    public bool Ok => ExitCode == 0;
    public string All => Errors.Length == 0 ? Output : Output.Length == 0 ? Errors : Output + Environment.NewLine + Errors;
}

/// <summary>Runs a command-line tool without a window, passing arguments as a list (no quoting mistakes), reading
/// its output as UTF-8 line by line. Cancelling kills it (and anything it started).</summary>
public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(string exe, IEnumerable<string> args, Action<string>? onOutput = null,
        Action<string>? onError = null, CancellationToken ct = default, string? workingDir = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDir ?? Path.GetTempPath(),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = new Process { StartInfo = psi };
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var outDone = new TaskCompletionSource();
        var errDone = new TaskCompletionSource();
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) { outDone.TrySetResult(); return; }
            lock (output) output.AppendLine(e.Data);
            onOutput?.Invoke(e.Data);
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) { errDone.TrySetResult(); return; }
            lock (errors) errors.AppendLine(e.Data);
            onError?.Invoke(e.Data);
        };
        p.Start();
        p.StandardInput.Close(); // tools that ask questions get "no answer" instead of waiting forever
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception) { }
            try { await p.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
            throw;
        }
        await Task.WhenAll(outDone.Task, errDone.Task).WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
        string o, e2;
        lock (output) o = output.ToString().TrimEnd();
        lock (errors) e2 = errors.ToString().TrimEnd();
        return new ProcessResult(p.ExitCode, o, e2);
    }

    /// <summary>A command line as text, for logs.</summary>
    public static string Show(string exe, IEnumerable<string> args) =>
        Quote(exe) + " " + string.Join(" ", args.Select(Quote));

    private static string Quote(string a) =>
        a.Length > 0 && !a.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '(' or ')') ? a : "\"" + a.Replace("\"", "\\\"") + "\"";
}
