using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFileOrganizer.Infrastructure.Persistence;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// What the first real run of the controller workflow showed (https://github.com/crack666/smart_file_organizer/issues/97):
/// the top level of a library root scanned with a trailing separator, weak candidates, the name of a source in an inbox,
/// and the size cap of the candidates. Same generated library and source as <see cref="FindingTargetsCommandTests"/>.
/// </summary>
public partial class FindingTargetsCommandTests
{
    private static List<string?> Names(JsonElement list) => list.EnumerateArray().Select(s => s.GetString()).ToList();

    /// <summary>Sets the drive label <c>sfo places</c> knows for a scanned root; the label of the test machine's drive is no fixture.</summary>
    private async Task SetPlaceLabelAsync(string root, string? label)
    {
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        Assert.Equal(1, await conn.ExecuteAsync("UPDATE places SET volume_label = @label WHERE root_path = @root", new { label, root }));
    }

    /// <summary>
    /// Done when: the top level of a library shows whether its root was stored with or without a trailing separator, in a
    /// structure-only scan and in a full one. Before, <c>library folder &lt;job&gt; ""</c> listed no subfolders for a root
    /// scanned as <c>...\share\</c>.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task LibraryFolder_ListsTheTopLevel_WithOrWithoutTrailingSeparatorAtTheRoot(bool trailing, bool structureOnly)
    {
        var root = trailing ? _library + Path.DirectorySeparatorChar : _library;
        string[] scan = structureOnly ? ["scan", root, "--role", "library", "--structure-only"] : ["scan", root, "--role", "library"];
        var job = (await OkAsync(null, scan)).GetProperty("job");
        // Stored in one spelling since 23.12.2026; roots stored with a separator before that: LibraryTreePathTests.
        Assert.Equal(_library, job.GetProperty("root_path").GetString());
        var library = job.GetProperty("id").GetInt64().ToString();

        foreach (var path in new[] { "", ".", "/", root, _library })
        {
            var top = await OkAsync("library", "folder", library, path);
            Assert.Equal(["Dokumente", "Fotos"], Names(top.GetProperty("subfolders")));
            Assert.Equal(2, top.GetProperty("folder").GetProperty("subdirs").GetInt32());
            Assert.Equal(12, top.GetProperty("folder").GetProperty("files").GetInt64());
        }
        var photos = await OkAsync("library", "folder", library, "Fotos");
        Assert.Equal(["Grillen 2016", "Skifahrt 2015"], Names(photos.GetProperty("subfolders")));
    }

    /// <summary>
    /// Done when: a candidate that fits only by period and kind of files (a broad folder of photos from many years) is no
    /// candidate of equal rank but listed apart under <c>weak_candidates</c>, without what the folder holds; the ski trip
    /// folder, whose short period holds the photos exactly, stays a candidate. The top level of the library, with counts,
    /// kinds of files and period, is in the head of the answer once.
    /// </summary>
    [Fact]
    public async Task Candidates_KeepPeriodAndKindOnlyCandidatesApart_AndListTheTopLevelOfEachLibrary()
    {
        // A broad folder: photos from 2010 to 2020, one per year.
        for (var year = 2010; year <= 2020; year++)
            Write(_library, $"Bilder/IMG_{year}0601_120000.jpg", $"lib {year}", new DateTime(year, 6, 1, 12, 0, 0));
        var (library, source) = await PrepareAsync();
        var job = source.ToString();
        var key = Str(PhotoBrief(await OkAsync("findings", job, "--summary")), "key");

        var candidates = await OkAsync("findings", "candidates", job, "--limit", "20");
        var group = Candidate(candidates, key).GetProperty("groups")[0];
        var strong = group.GetProperty("candidates").EnumerateArray().ToList();
        var weak = group.GetProperty("weak_candidates").EnumerateArray().ToList();

        Assert.Contains(strong, c => Str(c, "destination_relative") == "Fotos/Skifahrt 2015");
        Assert.DoesNotContain(strong, c => Str(c, "destination_relative").StartsWith("Bilder", StringComparison.Ordinal));
        Assert.All(strong, c => Assert.Contains(c.GetProperty("agrees").EnumerateArray(),
            a => a.GetString() is not ("period" or "file_type") || Str(c, "destination_relative") == "Fotos/Skifahrt 2015"));
        var broad = weak.Single(c => Str(c, "destination_relative") == "Bilder");
        Assert.Equal(library, broad.GetProperty("library_job_id").GetInt64());
        Assert.Equal(11, broad.GetProperty("files").GetInt64());
        Assert.All(broad.GetProperty("agrees").EnumerateArray(), a => Assert.Contains(a.GetString(), new[] { "period", "file_type" }));
        Assert.False(broad.TryGetProperty("folder", out _));
        Assert.DoesNotContain(weak, c => Str(c, "destination_relative") == "Fotos/Skifahrt 2015");

        // The top level, once per library.
        var head = candidates.GetProperty("libraries").EnumerateArray().Single();
        Assert.False(head.GetProperty("root_sensitive").GetBoolean());
        var top = head.GetProperty("top_level").EnumerateArray().ToList();
        Assert.Equal(["Bilder", "Dokumente", "Fotos"], top.Select(t => Str(t, "name")).ToList());
        var pictures = top.Single(t => Str(t, "name") == "Bilder");
        Assert.Equal(11, pictures.GetProperty("files").GetInt64());
        Assert.Equal(11, pictures.GetProperty("by_file_type").GetProperty("image").GetInt64());
        Assert.StartsWith("2010-06-01", Str(pictures.GetProperty("period"), "from"));
        Assert.StartsWith("2020-06-01", Str(pictures.GetProperty("period"), "to"));
        var fotos = top.Single(t => Str(t, "name") == "Fotos");
        Assert.Equal(2, fotos.GetProperty("subdirs").GetInt32());
        Assert.Equal(9, fotos.GetProperty("files").GetInt64());
        Assert.False(fotos.GetProperty("sensitive").GetBoolean());
    }

    /// <summary>
    /// Done when: the subfolder of a source in an inbox is named after its place (the drive label <c>sfo places</c> knows,
    /// with the folder name of the source root after it), and one part of a split finding is recorded into the inbox
    /// while the other part keeps its own decision. Without a label, or with <c>InboxNameFromPlace</c> off, it is the
    /// folder name of the source root as before.
    /// </summary>
    [Fact]
    public async Task APartGoesIntoTheInbox_InASubfolderNamedAfterThePlace()
    {
        foreach (var hhmm in new[] { "1500", "1530", "1600" })
            Write(_source, $"Neuer Ordner/IMG_20150208_{hhmm}00.jpg", $"wall {hhmm}", new DateTime(2015, 2, 8, int.Parse(hhmm[..2]), int.Parse(hhmm[2..]), 0));
        var library = (await OkAsync("scan", _library, "--role", "library", "--structure-only")).GetProperty("job").GetProperty("id").GetInt64();
        var source = (await OkAsync("scan", _source, "--role", "source")).GetProperty("job").GetProperty("id").GetInt64();
        var job = source.ToString();
        await OkAsync("compare", job, "--against", library.ToString());
        await OkAsync("bundles", "build", job);
        await DescribeMixedSourceAsync(source);
        await SetPlaceLabelAsync(_source, "Urlaub-Stick");

        var candidates = await OkAsync("findings", "candidates", job);
        Assert.Equal("Urlaub-Stick - fund", Str(candidates, "inbox_name"));
        var item = candidates.GetProperty("items").EnumerateArray().Single(i => Str(i, "kind") == "not_backed_up");
        Assert.True(item.GetProperty("split").GetBoolean());
        var groups = item.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(2, groups.Count);
        var wall = groups.Single(g => Str(g, "label").Contains("wall", StringComparison.Ordinal)).GetProperty("part").GetInt32();
        var ski = groups.Single(g => g.GetProperty("part").GetInt32() != wall).GetProperty("part").GetInt32();
        var key = Str(item, "key");

        var places = Places();
        var placed = await OkAsync(places, "findings", "place", job, key, "--part", wall.ToString(), "--status", "inbox",
            "--library", library.ToString(), "--reason", "A crack in a wall; no folder of the library is about the house.");
        var stored = placed.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(wall, stored.GetProperty("part").GetInt32());
        Assert.Equal("_Inbox/Urlaub-Stick - fund", Str(stored, "relative_path"));
        await OkAsync(places, "findings", "place", job, key, "--part", ski.ToString(), "--status", "existing_folder",
            "--library", library.ToString(), "--folder", "Fotos/Skifahrt 2015", "--reason", "The ski trip of the day before.");

        var finding = (await OkAsync("findings", job, "--kind", "not_backed_up")).GetProperty("items").EnumerateArray().Single();
        Assert.Equal("split", Str(finding, "target_status"));
        var parts = finding.GetProperty("target_parts").EnumerateArray().ToList();
        var wallPart = parts.Single(p => p.GetProperty("index").GetInt32() == wall);
        Assert.Equal("inbox", Str(wallPart, "status"));
        Assert.Equal("_Inbox/Urlaub-Stick - fund", Str(wallPart, "relative_path"));
        var skiPart = parts.Single(p => p.GetProperty("index").GetInt32() == ski);
        Assert.Equal("existing_folder", Str(skiPart, "status"));
        Assert.Equal("Fotos/Skifahrt 2015", Str(skiPart, "relative_path"));

        // Without a label: the folder name of the source root, as before.
        await SetPlaceLabelAsync(_source, null);
        Assert.Equal("fund", Str(await OkAsync("findings", "candidates", job), "inbox_name"));

        // With a label but the setting off: the folder name as well.
        await SetPlaceLabelAsync(_source, "Urlaub-Stick");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_dbPath)!, "settings.json"), """{ "LibraryMatch": { "InboxNameFromPlace": false } }""");
        Assert.Equal("fund", Str(await OkAsync("findings", "candidates", job), "inbox_name"));
    }

    /// <summary>
    /// Done when: <c>--max-kb</c> caps the page and <c>--offset</c> walks through every finding once, in the order of the
    /// whole list; a finding that alone is over the cap comes with fewer candidates per part (<c>candidates_kept</c>)
    /// instead of in full. Before, with <c>--max-kb 256</c> one finding of twelve parts came at about 590 kB.
    /// </summary>
    [Fact]
    public async Task MaxKbCapsThePage_OffsetWalksOn_AndAFindingOverTheCapIsCut()
    {
        Photos(_source, "Sonstiges", new DateTime(2018, 5, 1, 10, 0, 0), 3, "src");
        Photos(_source, "Kram", new DateTime(2019, 8, 1, 10, 0, 0), 3, "src");
        Photos(_source, "Zeug", new DateTime(2020, 10, 1, 10, 0, 0), 3, "src");
        for (var year = 2010; year <= 2020; year++)
            Write(_library, $"Bilder/IMG_{year}0601_120000.jpg", $"lib {year}", new DateTime(year, 6, 1, 12, 0, 0));
        var (_, source) = await PrepareAsync();
        var job = source.ToString();

        var whole = await OkAsync("findings", "candidates", job, "--limit", "20", "--max-kb", "4096");
        var keys = whole.GetProperty("items").EnumerateArray().Select(i => Str(i, "key")).ToList();
        Assert.True(keys.Count >= 4, whole.ToString());
        Assert.Equal(keys.Count, whole.GetProperty("total").GetInt32());
        Assert.False(whole.GetProperty("truncated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, whole.GetProperty("next_offset").ValueKind);
        Assert.All(whole.GetProperty("items").EnumerateArray(), i => Assert.Equal(JsonValueKind.Null, i.GetProperty("candidates_kept").ValueKind));
        static int Listed(JsonElement item) => item.GetProperty("groups").EnumerateArray()
            .Sum(g => g.GetProperty("candidates").GetArrayLength() + g.GetProperty("weak_candidates").GetArrayLength());
        var full = whole.GetProperty("items").EnumerateArray().ToDictionary(i => Str(i, "key"), Listed);
        Assert.Contains(full.Values, n => n > 0);

        // One kB: every finding is over the cap alone, so each page holds one, cut.
        var walked = new List<string>();
        var cut = 0;
        int? offset = 0;
        while (offset is { } at)
        {
            var page = await OkAsync("findings", "candidates", job, "--limit", "20", "--max-kb", "1", "--offset", at.ToString());
            Assert.Equal(at, page.GetProperty("offset").GetInt32());
            Assert.Equal(keys.Count, page.GetProperty("total").GetInt32());
            var item = page.GetProperty("items").EnumerateArray().Single();
            var key = Str(item, "key");
            walked.Add(key);
            var size = JsonSerializer.Serialize(item).Length;
            if (item.GetProperty("candidates_kept").ValueKind == JsonValueKind.Null)
            {
                Assert.True(size <= 1024 + 64 || full[key] == 0, item.ToString());   // fits whole, or has nothing to cut
            }
            else
            {
                var kept = item.GetProperty("candidates_kept").GetInt32();
                cut++;
                Assert.True(Listed(item) < full[key], item.ToString());
                Assert.All(item.GetProperty("groups").EnumerateArray(), g => Assert.True(g.GetProperty("candidates").GetArrayLength() <= kept));
                Assert.True(kept == 0 || size <= 1024 + 64, item.ToString());
            }
            offset = page.GetProperty("next_offset").ValueKind == JsonValueKind.Null ? null : page.GetProperty("next_offset").GetInt32();
            Assert.Equal(offset is not null, page.GetProperty("truncated").GetBoolean());
        }
        Assert.Equal(keys, walked);
        Assert.True(cut > 0);

        // A cap that holds more than one: as many whole findings as fit, the rest with --offset.
        var two = await OkAsync("findings", "candidates", job, "--max-kb", "4096", "--offset", "2");
        Assert.Equal(keys.Skip(2).ToList(), two.GetProperty("items").EnumerateArray().Select(i => Str(i, "key")).ToList());
        var past = await OkAsync("findings", "candidates", job, "--offset", "100");
        Assert.Empty(past.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, past.GetProperty("next_offset").ValueKind);
    }
}
