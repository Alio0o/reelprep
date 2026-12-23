using ReelPrep.Core.Scan;

namespace ReelPrep.Tests;

public sealed class ScanOnlyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("reelprep-only").FullName;

    public ScanOnlyTests()
    {
        foreach (var f in new[] { @"A\1.mkv", @"A\2.mkv", @"A\notes.txt", @"B\Sub\3.mkv", @"C\4.mkv" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Join(_root, f))!);
            File.WriteAllText(Path.Join(_root, f), "x");
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string rel) => Path.Join(_root, rel);

    private List<string> Scan(params string[] rel)
    {
        var paths = rel.Select(P).ToList();
        return [.. Scanner.Scan(Scanner.CommonFolder(paths)!, only: paths).Files.Select(f => Path.GetRelativePath(_root, f.Path))];
    }

    [Fact]
    public void One_video_is_scanned_without_its_neighbours()
    {
        Assert.Equal([@"A\1.mkv"], Scan(@"A\1.mkv"));
        Assert.Equal(P("A"), Scanner.CommonFolder([P(@"A\1.mkv")]));
    }

    [Fact]
    public void Videos_and_folders_together_list_each_video_once()
    {
        Assert.Equal([@"A\1.mkv", @"A\2.mkv", @"B\Sub\3.mkv"], Scan(@"A\1.mkv", "A", "B"));
        Assert.Equal([@"A\2.mkv", @"C\4.mkv"], Scan(@"C\4.mkv", @"A\2.mkv"));
    }

    [Fact]
    public void A_video_that_is_gone_or_a_text_file_is_left_out()
    {
        var r = Scanner.Scan(P("A"), only: [P(@"A\9.mkv"), P(@"A\notes.txt")]);
        Assert.Empty(r.Files);
        Assert.Single(r.Errors);
    }

    [Fact]
    public void The_common_folder_respects_whole_names_drives_and_shares()
    {
        Assert.Equal(@"D:\TV", Scanner.CommonFolder([@"D:\TV\Lost\1.mkv", @"D:\TV\Lost 2\1.mkv"]));
        Assert.Equal(@"\\nas\media", Scanner.CommonFolder([@"\\nas\media\a\1.mkv", @"\\nas\media\b\1.mkv"]));
        Assert.Equal(@"D:\", Scanner.CommonFolder([@"D:\1.mkv", @"D:\b\1.mkv"]));
        Assert.Null(Scanner.CommonFolder([@"C:\a\1.mkv", @"D:\a\1.mkv"]));
        Assert.Null(Scanner.CommonFolder([@"\\nas\media\1.mkv", @"\\nas\other\1.mkv"]));
    }

    [Fact]
    public void Without_a_pick_everything_is_scanned() => Assert.Equal(4, Scanner.Scan(_root).Files.Count);
}
