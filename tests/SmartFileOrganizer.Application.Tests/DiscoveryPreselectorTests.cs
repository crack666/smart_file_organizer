using SmartFileOrganizer.Application.Discovery;

namespace SmartFileOrganizer.Application.Tests;

/// <summary>
/// The read-only preselection over a metadata inventory (https://github.com/crack666/smart_file_organizer/issues/130),
/// on a synthetic inventory: a small tax folder beside large disk images, a cache, a photo cluster, a mixed download
/// folder, a hard link and an unreadable folder. Only metadata; no file exists.
/// </summary>
public class DiscoveryPreselectorTests
{
    private const string Root = @"X:\Daten";
    private const long MiB = 1024 * 1024;
    private static readonly DateTimeOffset Taken = new(2026, 12, 18, 1, 0, 0, TimeSpan.Zero);

    private static DiscoveryInventory Inventory(bool withFiles = true, IReadOnlyList<string>? unreadable = null, DateTimeOffset? taken = null)
    {
        var files = new List<InventoryFile>();
        void Add(string folder, string name, long bytes, int links = 1) =>
            files.Add(new InventoryFile($@"{Root}\{folder}\{name}", bytes, bytes, Taken, links));

        for (var i = 0; i < 4; i++)
            Add(@"Dokumente\Steuer 2023", $"Beleg{i}.pdf", 40 * 1024);
        for (var i = 0; i < 3; i++)
            Add("Abbilder", $"disk{i}.iso", 4000 * MiB);
        for (var i = 0; i < 900; i++)
            Add(@"AppData\Local\App\Cache", $"f_{i:x6}", 64 * 1024);
        Add(@"AppData\Local\App\Cache", "notiz.txt", 1024);   // a document inside a cache
        for (var i = 0; i < 120; i++)
            Add(@"Bilder\Urlaub 2019", $"IMG_20190704_{i:000000}.jpg", 3 * MiB);
        Add("Downloads", "rechnung.pdf", 80 * 1024, links: 2);
        Add("Downloads", "setup.zip", 900 * MiB);
        Add("Downloads", "film.mkv", 2000 * MiB);
        Add(@"Spiele\Install", "data.pak", 9000 * MiB);
        for (var i = 0; i < 30; i++)
            Add(@"repo\node_modules\lib", $"m{i}.js", 8 * 1024);
        Add(@"repo\node_modules\lib", "README.md", 2 * 1024);

        var folders = files
            .SelectMany(f => Ancestors(FolderOf(f.Path)).Select(a => (Folder: a, File: f)))
            .GroupBy(x => x.Folder, StringComparer.OrdinalIgnoreCase)
            .Select(g => new InventoryFolder(g.Key, g.Sum(x => x.File.Allocated), g.Sum(x => x.File.Size), g.Count(), 0, Taken))
            .ToList();
        folders.Add(new InventoryFolder($@"{Root}\Gesperrt", 0, 0, 0, 0, Taken));
        return new DiscoveryInventory(
            new InventoryScan("mft", Root, taken ?? Taken, 0, unreadable ?? [$@"{Root}\Gesperrt"], [], false, false),
            folders, withFiles ? files : null);
    }

    private static IEnumerable<string> Ancestors(string folder)
    {
        for (var f = folder; f.Length >= Root.Length; f = FolderOf(f))
            yield return f;
    }

    // The inventory paths are Windows paths on every host: Path.GetDirectoryName does not split them on Linux.
    private static string FolderOf(string path) => path[..path.LastIndexOf('\\')];

    private static DiscoveryResult Select(DiscoveryInventory inventory, int slots = 6) =>
        DiscoveryPreselector.Select(inventory, new DiscoveryOptions { Slots = slots }, Taken.AddHours(1));

    [Fact]
    public void SmallDocuments_AreProposed_BesideFolderTenThousandTimesTheirSize()
    {
        var result = Select(Inventory());

        var tax = Assert.Single(result.Candidates, c => c.Path == $@"{Root}\Dokumente\Steuer 2023");
        Assert.Equal(DiscoveryLanes.Personal, tax.Lane);
        Assert.Contains("4 document(s)", tax.Reasons[0]);
        Assert.Contains(result.Candidates, c => c.Path == $@"{Root}\Bilder\Urlaub 2019" && c.Lane == DiscoveryLanes.Personal);
        Assert.Contains(result.Candidates, c => c.Path == $@"{Root}\Downloads" && c.Lane == DiscoveryLanes.Personal);
    }

    [Fact]
    public void ARankingByBytesAlone_WouldHaveLostTheDocuments()
    {
        var inventory = Inventory();
        var byBytes = inventory.Folders.Where(f => f.Path != Root).OrderByDescending(f => f.Allocated).Take(6).Select(f => f.Path);
        Assert.DoesNotContain($@"{Root}\Dokumente\Steuer 2023", byBytes);
        Assert.Contains(Select(inventory).Candidates, c => c.Path == $@"{Root}\Dokumente\Steuer 2023");
    }

    [Fact]
    public void CachesAndDependencies_GoToTheTechnicalList_AndTheDocumentInThemIsCounted()
    {
        var result = Select(Inventory());

        Assert.DoesNotContain(result.Candidates, c => c.Path.Contains(@"\Cache", StringComparison.Ordinal) || c.Path.Contains("node_modules", StringComparison.Ordinal));
        Assert.Contains(result.Technical, t => t.Path == $@"{Root}\AppData\Local\App\Cache");
        Assert.Contains(result.Technical, t => t.Path == $@"{Root}\repo\node_modules");
        Assert.DoesNotContain(result.Technical, t => t.Path == $@"{Root}\repo\node_modules\lib");   // only the topmost
        Assert.Contains(result.Gaps, g => g.StartsWith("2 document or photo file(s)", StringComparison.Ordinal));
    }

    [Fact]
    public void LargeArchivesAndImages_EnterTheBulkLane_WithoutAClaimOnTheirContent()
    {
        var result = Select(Inventory());

        var images = Assert.Single(result.Candidates, c => c.Path == $@"{Root}\Abbilder");
        Assert.Equal(DiscoveryLanes.Bulk, images.Lane);
        Assert.Contains("content not checked", images.Reasons[0]);
    }

    [Fact]
    public void UnreadableFolders_AreGaps_NeverSilentlyEmpty()
    {
        var result = Select(Inventory());

        Assert.Contains($@"unreadable, not judged: {Root}\Gesperrt", result.Gaps);
        Assert.DoesNotContain(result.Candidates, c => c.Path == $@"{Root}\Gesperrt");
    }

    [Fact]
    public void HardLinks_AreNamedInTheReasons()
    {
        var downloads = Assert.Single(Select(Inventory()).Candidates, c => c.Path == $@"{Root}\Downloads");
        Assert.Contains(downloads.Reasons, r => r.Contains("hard-linked", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutAFileList_OnlyBytesDecide_AndTheGapSaysSo()
    {
        var result = Select(Inventory(withFiles: false));

        Assert.All(result.Candidates, c => Assert.Equal(DiscoveryLanes.Size, c.Lane));
        Assert.Contains(result.Gaps, g => g.StartsWith("no file list", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOldInventory_IsMarked()
    {
        var result = DiscoveryPreselector.Select(Inventory(), new DiscoveryOptions { Slots = 6 }, Taken.AddDays(3));
        Assert.Contains(result.Gaps, g => g.Contains("measure again before acting", StringComparison.Ordinal));
    }

    [Fact]
    public void ASelectedFolderBelowAnother_IsMergedIntoIt()
    {
        var result = Select(Inventory(), slots: 30);

        Assert.All(result.Candidates, c => Assert.DoesNotContain(result.Candidates, o => o != c && c.Path.StartsWith(o.Path + @"\", StringComparison.OrdinalIgnoreCase)));
        Assert.True(result.FilesSelected <= result.FilesTotal);
    }

    [Fact]
    public void TheParentOfACacheOrOfAProposedFolder_DoesNotComeBackThroughItsBytes()
    {
        var result = Select(Inventory(), slots: 30);

        Assert.DoesNotContain(result.Candidates, c => c.Path == $@"{Root}\AppData\Local\App" || c.Path == $@"{Root}\repo");
        Assert.DoesNotContain(result.Candidates, c => c.Path == $@"{Root}\Bilder" || c.Path == $@"{Root}\Dokumente");
    }

    [Fact]
    public void ADriveRoot_IsATarget_LikeAnyFolder()
    {
        var inventory = new DiscoveryInventory(
            new InventoryScan("mft", @"X:\", Taken, 0, [], [], false, false),
            [new InventoryFolder(@"X:\Briefe", 4096, 100, 1, 0, Taken), new InventoryFolder(@"X:\Spiel", 1L << 30, 1L << 30, 1, 0, Taken)],
            [new InventoryFile(@"X:\Briefe\brief.pdf", 4096, 100, Taken), new InventoryFile(@"X:\Spiel\data.pak", 1L << 30, 1L << 30, Taken)]);

        var result = Select(inventory, slots: 2);

        Assert.Equal([@"X:\Briefe", @"X:\Spiel"], result.Candidates.Select(c => c.Path));
    }

    [Fact]
    public void TheSameInventory_GivesTheSameProposal()
    {
        var a = Select(Inventory()).Candidates.Select(c => c.Path);
        var b = Select(Inventory()).Candidates.Select(c => c.Path);
        Assert.Equal(a, b);
    }

    [Fact]
    public void TheSpeicherfresserReports_AreRead()
    {
        const string folders = """
            {"command":"folders","basis":"allocated","target":{"path":"X:\\Daten","allocated":12288,"size":5003,"files":2,"folders":3},
             "scan":{"source":"dir","elevated":false,"seconds":0.02,"skippedEntries":1,"unreadable":["X:\\Daten\\Gesperrt"],"notes":["n"]},
             "folders":[{"path":"X:\\Daten\\a","allocated":8192,"size":5000,"percent":66.67,"files":1,"folders":1,"modified":"2026-12-18T01:37:35Z"},
                        {"path":"X:\\Daten\\c","allocated":4096,"size":3,"percent":33.33,"files":1,"folders":0,"modified":"2026-12-18T01:37:35Z"}]}
            """;
        const string files = """
            {"command":"files","target":{"path":"X:\\Daten","allocated":12288,"size":5003,"files":2,"folders":3},"scan":{"source":"dir"},
             "files":[{"path":"X:\\Daten\\a\\x.pdf","allocated":8192,"size":5000,"percent":66.67,"modified":"2026-12-18T01:37:35Z","links":2},
                      {"path":"X:\\Daten\\c\\y.txt","allocated":4096,"size":3,"percent":33.33,"modified":"2026-12-18T01:37:35Z"}]}
            """;

        var inventory = SpeicherfresserReports.Read(folders, files);

        Assert.Equal("dir", inventory.Scan.Source);
        Assert.Equal(@"X:\Daten", inventory.Scan.Target);
        Assert.Equal(1, inventory.Scan.SkippedEntries);
        Assert.Equal([@"X:\Daten\Gesperrt"], inventory.Scan.Unreadable);
        Assert.Equal(2, inventory.Folders.Count);
        Assert.Equal(2, inventory.Files!.Count);
        Assert.Equal(2, inventory.Files[0].Links);
        Assert.False(inventory.Scan.FileLimit);
        Assert.Throws<FormatException>(() => SpeicherfresserReports.Read(files, null));
        Assert.Throws<FormatException>(() => SpeicherfresserReports.Read(folders, files.Replace(@"X:\\Daten", @"Y:\\Anders", StringComparison.Ordinal)));
    }
}
