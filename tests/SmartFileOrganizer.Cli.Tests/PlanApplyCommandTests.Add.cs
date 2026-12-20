using System.Text.Json;
using SmartFileOrganizer.Application.Evaluation;
using SmartFileOrganizer.Application.Plans;
using SmartFileOrganizer.Cli.Contract;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// <c>sfo plan add</c> (https://github.com/crack666/smart_file_organizer/issues/136): files a library holds already and
/// disposable files, which no finding carries into a plan, as proposals under the same rules. Same generated source and
/// library as the other tests of this class, with a folder of copies, an installer and a program beside them.
/// </summary>
public partial class PlanApplyCommandTests
{
    [Fact]
    public async Task Add_BackedUpAndDisposable_RunOnlyWhenApproved_AndUndoRestoresTheSameTree()
    {
        WriteCopies();
        var (job, library) = await PrepareAsync();
        var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        // Never by itself.
        var created = await ActionsAsync(plan);
        Assert.DoesNotContain(created, a => Str(a, "finding_kind") == "none");
        Assert.DoesNotContain(created, a => Str(a, "relative_path")!.StartsWith("Kopie/", StringComparison.Ordinal) && Str(a, "kind") != "leave");
        var tree = Snapshot(_tree);
        var held = Snapshot(_library);

        var added = await OkAsync("plan", "add", plan, "--backed-up", "--disposable", "--by", "agent");
        Assert.Equal(2, added.GetProperty("added").GetProperty("delete_source").GetProperty("actions").GetInt64());
        Assert.Equal(1, added.GetProperty("added").GetProperty("discard").GetProperty("actions").GetInt64());
        Assert.Equal(tree, Snapshot(_tree));
        Assert.Equal(held, Snapshot(_library));

        var actions = (await ActionsAsync(plan)).Where(a => Str(a, "finding_kind") == "none").ToList();
        Assert.Equal(["Downloads/setup_tool_1.2.exe", "Kopie/IMG_1.jpg", "Kopie/IMG_2.jpg"],
            actions.Select(a => Str(a, "relative_path")).Order(StringComparer.Ordinal));
        Assert.All(actions, a => Assert.Equal(("proposed", "agent", 0),
            (Str(a, "state"), Str(a, "origin"), a.GetProperty("problems").GetArrayLength())));
        var copy = actions.Single(a => Str(a, "relative_path") == "Kopie/IMG_1.jpg");
        Assert.Equal((Path.Combine(_library, "Fotos", "Sicherung", "IMG_1.jpg"), library, "added-backed_up"),
            (Str(copy, "target"), copy.GetProperty("library_job_id").GetInt64(), Str(copy, "finding_key")));
        Assert.Equal("discard", Str(actions.Single(a => Str(a, "finding_key") == "added-disposable"), "kind"));

        // A proposal does not run.
        Assert.Empty(Items(await OkAsync("plan", "apply", plan, "--execute")));
        Assert.Equal(tree, Snapshot(_tree));

        await OkAsync("plan", "approve", plan, "--all");
        await OkAsync("plan", "apply", plan, "--execute");
        Assert.Equal(tree, Snapshot(_tree));
        var removed = await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        Assert.All(Items(removed), i => Assert.Equal("executed", Str(i, "state")));
        foreach (var a in actions)
            Assert.False(File.Exists(Str(a, "source_path")));
        // The library keeps its copies; what went lies in the hold folder.
        Assert.Subset(Snapshot(_library).ToHashSet(), held.ToHashSet());

        await OkAsync("plan", "undo", plan, "--execute");
        Assert.Equal(tree, Snapshot(_tree));
        Assert.Equal(held, Snapshot(_library));
    }

    [Fact]
    public async Task Add_LeavesOutASensitiveFile_AndAFileWhoseLibraryCopyIsGone_AndApplyRefusesAChangedCopy()
    {
        WriteCopies();
        // The library holds the password list too: it is backed up and still never added.
        File.Copy(Path.Combine(_tree, "Privat", "passwoerter.txt"), Path.Combine(_library, "Fotos", "Sicherung", "passwoerter.txt"));
        var (job, _) = await PrepareAsync();
        var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        var tree = Snapshot(_tree);

        File.Delete(Path.Combine(_library, "Fotos", "Sicherung", "IMG_1.jpg"));
        var added = await OkAsync("plan", "add", plan, "--backed-up");
        Assert.Equal(1, added.GetProperty("added").GetProperty("delete_source").GetProperty("actions").GetInt64());
        Assert.Equal(("target_missing", "sensitive"), (SkipReason(added, "Kopie/IMG_1.jpg"), SkipReason(added, "Privat/passwoerter.txt")));
        Assert.Equal(2, added.GetProperty("skipped_total").GetInt64());
        var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "finding_kind") == "none")).ToString();

        // The same length and time, another content: only reading it whole tells.
        var copy = Path.Combine(_library, "Fotos", "Sicherung", "IMG_2.jpg");
        var time = File.GetLastWriteTimeUtc(copy);
        File.WriteAllText(copy, File.ReadAllText(copy).Replace("copy 2", "copy X"));
        File.SetLastWriteTimeUtc(copy, time);
        await OkAsync("plan", "approve", plan, "--action", action);
        var run = await SfoAsync("plan", "apply", plan, "--execute", "--action", action);
        Assert.Equal("plan_run_incomplete", run.ErrorCode());
        Assert.Equal("failed", Str(Assert.Single(Items(run.Result())), "state"));
        Assert.Empty(Items(await OkAsync("plan", "apply", plan, "--remove-sources", "--execute")));
        Assert.Equal(tree, Snapshot(_tree));
    }

    [Fact]
    public async Task Add_ACopyGoneBetweenTheSteps_KeepsTheOriginal()
    {
        WriteCopies();
        var (job, _) = await PrepareAsync();
        var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        var tree = Snapshot(_tree);
        await OkAsync("plan", "add", plan, "--backed-up", "--under", "Kopie");
        await OkAsync("plan", "approve", plan, "--dir", "Kopie");
        await OkAsync("plan", "apply", plan, "--execute");
        File.Delete(Path.Combine(_library, "Fotos", "Sicherung", "IMG_1.jpg"));
        File.Delete(Path.Combine(_library, "Fotos", "Sicherung", "IMG_2.jpg"));
        Assert.Equal("plan_run_incomplete", (await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute")).ErrorCode());
        Assert.Equal(tree, Snapshot(_tree));
    }

    [Fact]
    public async Task Add_TakesAProgramFolderWholeOrNotAtAll_KeepsToTheFolder_AndAddsNothingTwice()
    {
        WriteCopies();
        // A program whose executable counts as disposable while its data does not: without the executable it is broken.
        Folder("Werkzeug", "unit");
        Write("Werkzeug/tool.exe", "software_installer", "MZ tool");
        Write("Werkzeug/projekt.dat", "unknown", "work of a person");
        WriteTruth();
        var (job, _) = await PrepareAsync();
        var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();

        var copies = await OkAsync("plan", "add", plan, "--backed-up", "--disposable", "--under", "Kopie");
        Assert.Equal(0, copies.GetProperty("added").GetProperty("discard").GetProperty("actions").GetInt64());
        Assert.Equal(2, copies.GetProperty("added").GetProperty("delete_source").GetProperty("actions").GetInt64());

        var rest = await OkAsync("plan", "add", plan, "--backed-up", "--disposable");
        Assert.Equal(0, rest.GetProperty("added").GetProperty("delete_source").GetProperty("actions").GetInt64());
        Assert.Equal(("in_plan", "part_of_whole"), (SkipReason(rest, "Kopie/IMG_1.jpg"), SkipReason(rest, "Werkzeug/tool.exe")));
        Assert.DoesNotContain(await ActionsAsync(plan), a => Str(a, "relative_path")!.StartsWith("Werkzeug/", StringComparison.Ordinal));

        var usage = await SfoAsync("plan", "add", plan);
        Assert.Equal((ExitCodes.Usage, "usage"), (usage.ExitCode, usage.ErrorCode()));
        Assert.Equal("plan_not_found", (await SfoAsync("plan", "add", "999", "--backed-up")).ErrorCode());
    }

    [Theory]
    [InlineData("copy", "part_of_whole")]
    [InlineData("move", null)]
    public async Task Add_KeepsAProgramFolderTogether_WhenAnotherFileOfItIsOnlyCopied(string kind, string? skipped)
    {
        WriteCopies();
        // copy leaves the original in the folder for good, so the folder stays and must keep its executable.
        Folder("Werkzeug", "unit");
        Write("Werkzeug/tool.exe", "software_installer", "MZ tool");
        Write("Werkzeug/passwoerter.txt", "document", "user: tool password: 1234", ["credentials"]);
        WriteTruth();
        var (job, _) = await PrepareAsync();
        var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        var secret = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Werkzeug/passwoerter.txt")).ToString();
        await OkAsync("plan", "set", plan, secret, "--kind", kind, "--target", "Privat/tool.txt");

        var added = await OkAsync("plan", "add", plan, "--disposable", "--under", "Werkzeug");
        Assert.Equal(skipped is null ? 1 : 0, added.GetProperty("added").GetProperty("discard").GetProperty("actions").GetInt64());
        if (skipped is not null)
            Assert.Equal(skipped, SkipReason(added, "Werkzeug/tool.exe"));
    }

    [Fact]
    public async Task Add_TakesNothingFromAManagedArea()
    {
        WriteCopies();
        var (job, _) = await PrepareAsync();
        var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        _managed.AddRange([Path.Combine(_tree, "Kopie"), Path.Combine(_tree, "Downloads")]);

        var added = await OkAsync("plan", "add", plan, "--backed-up", "--disposable");
        Assert.Equal(("source_in_managed_area", "source_in_managed_area"),
            (SkipReason(added, "Kopie/IMG_1.jpg"), SkipReason(added, "Downloads/setup_tool_1.2.exe")));
        Assert.DoesNotContain(await ActionsAsync(plan), a => Str(a, "finding_kind") == "none");
    }

    private static string? SkipReason(JsonElement added, string path) =>
        Assert.Single(Strings(added.GetProperty("skipped_files").EnumerateArray().Single(s => Str(s, "relative_path") == path), "reasons"));

    /// <summary>A folder of photos the library holds under another name, and an installer.</summary>
    private void WriteCopies()
    {
        Folder("Kopie", "uniform");
        Directory.CreateDirectory(Path.Combine(_library, "Fotos", "Sicherung"));
        foreach (var i in new[] { 1, 2 })
        {
            Write($"Kopie/IMG_{i}.jpg", "photo", $"copy {i} " + new string('y', 400));
            File.Copy(Path.Combine(_tree, "Kopie", $"IMG_{i}.jpg"), Path.Combine(_library, "Fotos", "Sicherung", $"IMG_{i}.jpg"));
        }
        Write("Downloads/setup_tool_1.2.exe", "software_installer", "MZ installer");
        WriteTruth();
    }

    private void WriteTruth() => File.WriteAllText(Path.Combine(_corpus, EvalTruth.FileName), JsonSerializer.Serialize(
        new EvalTruthDocument(EvalTruth.SchemaVersion, new EvalCorpusInfo("apply-test", 1, 7), "tree", _dirs, _files), EvalJson.Options));
}
