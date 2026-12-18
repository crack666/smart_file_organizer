using System.Diagnostics;
using System.Text.Json;
using SmartFileOrganizer.Cli.Contract;
using SmartFileOrganizer.Application.Tests;
using SmartFileOrganizer.Tests.Support;
using Xunit.Abstractions;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// <c>sfo discover</c> (https://github.com/crack666/smart_file_organizer/issues/130): reads two Speicherfresser
/// reports, proposes folders, touches neither a database nor the target.
/// </summary>
public class DiscoverCommandTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"sfo_discover_{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { FileSystemLinks.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed record Run(int ExitCode, string Stdout, string Stderr);

    private async Task<Run> SfoAsync(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await SfoApp.RunAsync([.. args, "--db", Path.Combine(_dir, "state", "data.db")], new CliHost { Out = stdout, Error = stderr });
        return new Run(exit, stdout.ToString(), stderr.ToString());
    }

    private static string Report(string command, string target, IEnumerable<object> entries) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["command"] = command,
            ["target"] = new { path = target, allocated = 1L << 30, size = 1L << 30, files = 3, folders = 3 },
            ["scan"] = new { source = "mft", skippedEntries = 0, unreadable = Array.Empty<string>() },
            [command] = entries
        });

    [Fact]
    public async Task Discover_ProposesTheDocumentFolder_AndCreatesNoDatabase()
    {
        var folders = Path.Combine(_dir, "folders.json");
        var files = Path.Combine(_dir, "files.json");
        File.WriteAllText(folders, Report("folders", @"X:\D", [
            new { path = @"X:\D\Briefe", allocated = 8192, size = 100, files = 1, folders = 0 },
            new { path = @"X:\D\Spiel", allocated = 1L << 30, size = 1L << 30, files = 1, folders = 0 },
            new { path = @"X:\D\.cache", allocated = 1L << 20, size = 1L << 20, files = 1, folders = 0 }]));
        File.WriteAllText(files, Report("files", @"X:\D", [
            new { path = @"X:\D\Briefe\brief.pdf", allocated = 8192, size = 100 },
            new { path = @"X:\D\Spiel\data.pak", allocated = 1L << 30, size = 1L << 30 },
            new { path = @"X:\D\.cache\blob", allocated = 1L << 20, size = 1L << 20 }]));

        var run = await SfoAsync("discover", folders, "--files", files, "--slots", "1", "--json");

        Assert.Equal(ExitCodes.Ok, run.ExitCode);
        using var doc = JsonDocument.Parse(run.Stdout);
        var result = doc.RootElement.GetProperty("result");
        var candidate = Assert.Single(result.GetProperty("candidates").EnumerateArray());
        Assert.Equal(@"X:\D\Briefe", candidate.GetProperty("path").GetString());
        Assert.Equal("personal", candidate.GetProperty("lane").GetString());
        Assert.Equal(@"X:\D\.cache", Assert.Single(result.GetProperty("technical").EnumerateArray()).GetProperty("path").GetString());
        Assert.False(File.Exists(Path.Combine(_dir, "state", "data.db")));

        var text = await SfoAsync("discover", folders, "--files", files, "--slots", "1");
        Assert.Contains("[personal] X:\\D\\Briefe", text.Stdout);
    }

    [Fact]
    public async Task Discover_RefusesAReportOfAnotherKind_AndAMissingFile()
    {
        var files = Path.Combine(_dir, "files.json");
        File.WriteAllText(files, Report("files", @"X:\D", []));

        var wrong = await SfoAsync("discover", files, "--json");
        Assert.Equal(ExitCodes.Failure, wrong.ExitCode);
        Assert.Contains(ErrorCodes.InventoryInvalid, wrong.Stdout);

        var missing = await SfoAsync("discover", Path.Combine(_dir, "nope.json"), "--json");
        Assert.Equal(ExitCodes.Failure, missing.ExitCode);
        Assert.Contains(ErrorCodes.PathNotFound, missing.Stdout);
    }

    /// <summary>
    /// The fixture measurement of docs/discovery.md: a generated folder with a small tax folder, large disk images, a
    /// cache, a dependency folder, a photo cluster, a mixed download folder, a hard link, a junction and an
    /// unreadable folder. Inventory by the Speicherfresser command line (path in <c>SFO_SPEICHERFRESSER</c>), proposal
    /// by <c>sfo discover</c>, then <c>sfo scan</c> of the whole folder against <c>sfo scan</c> of the proposal.
    /// Skipped without the scanner. Run: <c>SFO_SPEICHERFRESSER=&lt;exe&gt; dotnet test --filter FixtureMeasurement
    /// --logger "console;verbosity=detailed"</c>.
    /// </summary>
    [SpeicherfresserFact]
    public async Task FixtureMeasurement_KeepsTheRelevantAreas()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "fixture")).FullName;
        string Folder(string relative) => Directory.CreateDirectory(Path.Combine(root, relative)).FullName;

        var tax = Folder(@"Dokumente\Steuer 2023");
        for (var i = 0; i < 5; i++)
            File.WriteAllBytes(Path.Combine(tax, $"Beleg{i}.pdf"), GeneratedFiles.PdfWithText($"Beleg {i}"));
        var images = Folder("Abbilder");
        for (var i = 0; i < 3; i++)
            File.WriteAllBytes(Path.Combine(images, $"disk{i}.iso"), new byte[48 << 20]);
        var cache = Folder(@"AppData\Local\App\Cache");
        for (var i = 0; i < 1500; i++)
            File.WriteAllBytes(Path.Combine(cache, $"f_{i:x6}"), new byte[4096]);
        var modules = Folder(@"repo\node_modules\lib");
        for (var i = 0; i < 800; i++)
            File.WriteAllText(Path.Combine(modules, $"m{i}.js"), $"module.exports = {i};");
        var photos = Folder(@"Bilder\Urlaub 2019");
        for (var i = 0; i < 150; i++)
            File.WriteAllBytes(Path.Combine(photos, $"IMG_20190704_{i:000000}.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, (byte)i, 1, 2, 3, 0xFF, 0xD9]);
        var downloads = Folder("Downloads");
        File.WriteAllBytes(Path.Combine(downloads, "rechnung.pdf"), GeneratedFiles.PdfWithText("Rechnung"));
        File.WriteAllBytes(Path.Combine(downloads, "setup.zip"), new byte[70 << 20]);
        FileSystemLinks.HardLink(Path.Combine(downloads, "Beleg0-Kopie.pdf"), Path.Combine(tax, "Beleg0.pdf"));
        FileSystemLinks.DirectoryLink(Path.Combine(downloads, "Verknuepfung"), Folder("Dokumente"));
        var locked = Folder("Gesperrt");
        File.WriteAllText(Path.Combine(locked, "geheim.txt"), "nicht lesbar");
        FileSystemLinks.MakeUnreadable(locked);
        try
        {
            var exe = Environment.GetEnvironmentVariable("SFO_SPEICHERFRESSER")!;
            var clock = Stopwatch.StartNew();
            var foldersJson = Path.Combine(_dir, "folders.json");
            var filesJson = Path.Combine(_dir, "files.json");
            File.WriteAllText(foldersJson, Scanner(exe, "folders", root));
            File.WriteAllText(filesJson, Scanner(exe, "files", root));
            var inventorySeconds = clock.Elapsed.TotalSeconds;

            clock.Restart();
            var discover = await SfoAsync("discover", foldersJson, "--files", filesJson, "--slots", "6", "--top", "100000", "--json");
            var discoverSeconds = clock.Elapsed.TotalSeconds;
            Assert.Equal(ExitCodes.Ok, discover.ExitCode);
            using var doc = JsonDocument.Parse(discover.Stdout);
            var result = doc.RootElement.GetProperty("result");
            var candidates = result.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("path").GetString()!).ToList();
            output.WriteLine(discover.Stdout);

            foreach (var relevant in new[] { tax, photos, downloads })
                Assert.Contains(candidates, c => relevant.Equals(c, StringComparison.OrdinalIgnoreCase) || relevant.StartsWith(c + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(candidates, c => Path.GetRelativePath(root, c).StartsWith("AppData", StringComparison.Ordinal)
                                                   || Path.GetRelativePath(root, c).StartsWith("repo", StringComparison.Ordinal));
            Assert.Contains(result.GetProperty("gaps").EnumerateArray(), g => g.GetString()!.Contains("Gesperrt", StringComparison.Ordinal));

            clock.Restart();
            var full = await SfoAsync("scan", root, "--json");
            var fullSeconds = clock.Elapsed.TotalSeconds;
            var fullFiles = Files(full);

            clock.Restart();
            long proposedFiles = 0;
            foreach (var candidate in candidates)
                proposedFiles += Files(await SfoAsync("scan", candidate, "--json"));
            var proposedSeconds = clock.Elapsed.TotalSeconds;

            output.WriteLine($"inventory {inventorySeconds:0.00} s, discover {discoverSeconds:0.00} s, " +
                             $"sfo scan whole {fullSeconds:0.00} s / {fullFiles} files, " +
                             $"sfo scan of {candidates.Count} proposed {proposedSeconds:0.00} s / {proposedFiles} files, " +
                             $"peak working set {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MiB (test process)");
            Assert.True(proposedFiles <= fullFiles, $"{proposedFiles} proposed against {fullFiles} in the whole scan");
        }
        finally
        {
            FileSystemLinks.MakeReadable(locked);
        }
    }

    private static long Files(Run run)
    {
        Assert.True(run.ExitCode == ExitCodes.Ok, run.Stdout + run.Stderr);
        using var doc = JsonDocument.Parse(run.Stdout);
        return doc.RootElement.GetProperty("result").GetProperty("job").GetProperty("files_processed").GetInt64();
    }

    private static string Scanner(string exe, string command, string target)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { command, target, "--source", "dir", "--top", "100000", "--json", "-q" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{exe} {command}: exit {process.ExitCode} {process.StandardError.ReadToEnd()}");
        return stdout;
    }
}

/// <summary>Runs only where <c>SFO_SPEICHERFRESSER</c> names the Speicherfresser command line (Windows).</summary>
public sealed class SpeicherfresserFactAttribute : FactAttribute
{
    public SpeicherfresserFactAttribute()
    {
        var exe = Environment.GetEnvironmentVariable("SFO_SPEICHERFRESSER");
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(exe) || !File.Exists(exe))
            Skip = "Needs the Speicherfresser command line: set SFO_SPEICHERFRESSER to speicherfresser.exe (Windows).";
        else
        {
            var why = FileSystemLinks.Unavailable(LinkNeed.UnreadableDirectory) ?? FileSystemLinks.Unavailable(LinkNeed.DirectoryLink)
                      ?? FileSystemLinks.Unavailable(LinkNeed.HardLink);
            if (why is not null)
                Skip = $"Skipped on this machine: {why}";
        }
    }
}
