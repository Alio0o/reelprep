using ReelPrep.Core.Run;

namespace ReelPrep.Tests;

[Collection("media")]
public sealed class RunReportTests(MediaFixture media)
{
    /// <summary>Two runs started in the same second each get a report folder of their own.</summary>
    [Fact]
    public void Same_second_runs_get_their_own_report()
    {
        _ = media;
        var start = new DateTime(2026, 12, 19, 17, 0, 0);
        using var a = new RunReport("Same second test", "C:\\x", "", start);
        using var b = new RunReport("Same second test", "C:\\x", "", start);
        Assert.NotEqual(a.Dir, b.Dir);
        Assert.EndsWith("(2)", b.Dir);
        Assert.True(File.Exists(Path.Join(a.Dir, "commands.log")));
        Assert.True(File.Exists(Path.Join(b.Dir, "commands.log")));
    }
}
