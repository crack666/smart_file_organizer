using SmartFileOrganizer.Application.Plans;
using SmartFileOrganizer.Tests.Support;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// The review of 31.12.2026 with one question: can a run lose, overwrite or misplace a file? Everything lies in the temp
/// folder of the test.
/// </summary>
public partial class PlanApplyCommandTests
{
    private string Invoice => Path.Combine(_tree, "Downloads", "Rechnung_Strom.pdf");

    /// <summary>Somebody worked on a file in the hold folder: that content exists nowhere else, so the purge leaves it.</summary>
    [Theory]
    [InlineData("move")]
    [InlineData("discard")]
    public async Task Purge_KeepsAHeldFileThatChangedInTheHoldFolder(string kind)
    {
        var plan = await ApprovedPlanAsync();
        var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Downloads/Rechnung_Strom.pdf")).ToString();
        if (kind == "discard")
        {
            await OkAsync("plan", "set", plan, action, "--kind", kind);
            await OkAsync("plan", "approve", plan, "--action", action);
        }
        await OkAsync("plan", "apply", plan, "--execute");
        await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        var held = Held(plan, "Rechnung_Strom.pdf");
        File.WriteAllText(held, "%PDF-1.4 power, with my notes");

        var purge = (await SfoAsync("plan", "purge", plan, "--execute")).Result();

        Assert.Equal("%PDF-1.4 power, with my notes", File.ReadAllText(held));
        var item = Items(purge).Single(i => Id(i).ToString() == action);
        Assert.Equal("partial", Str(item, "outcome"));
        Assert.Contains("held_changed", Strings(item, "reasons"));
        Assert.Contains(held, Str(item, "detail"));
    }

    /// <summary>
    /// The run is cut off right after the original went to the hold folder, and a new file takes its old name before the
    /// next run. The journal must still know the held original, or undo and purge would never look at it again.
    /// </summary>
    [Fact]
    public async Task ACutOffHold_WithANewFileAtTheOldPlace_IsStillKnown_AndComesBack()
    {
        var plan = await ApprovedPlanAsync();
        var original = Hash(Invoice);
        await OkAsync("plan", "apply", plan, "--execute");
        var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Downloads/Rechnung_Strom.pdf"));
        var hold = Path.Combine(_tree, PlanExecutor.HoldFolderName, $"plan-{plan}", $"action-{action}", "Downloads", "Rechnung_Strom.pdf");
        _hook = (point, path) =>
        {
            if (point != PlanExecutionHooks.BeforeHold || path != Invoice) return;
            File.Move(Invoice, hold);
            throw new SimulatedCrash();
        };
        await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute");
        _hook = null;
        File.WriteAllText(Invoice, "a new invoice under the old name");

        var undo = await SfoAsync("plan", "undo", plan, "--execute");
        Assert.Contains("original_occupied", undo.Stdout);
        Assert.Equal(original, Hash(hold));
        Assert.Equal("a new invoice under the old name", File.ReadAllText(Invoice));

        File.Delete(Invoice);
        await OkAsync("plan", "undo", plan, "--execute");
        Assert.Equal(original, Hash(Invoice));
    }

    /// <summary>
    /// Another medium under the same path (a second stick on the same drive letter) shows neither the original nor the
    /// held file. That says nothing about the step, so it stays open until the right medium is back.
    /// </summary>
    [Fact]
    public async Task ACutOffHold_WhileAnotherMediumLiesAtTheRoot_IsNotJudged()
    {
        var plan = await ApprovedPlanAsync();
        var tree = Snapshot(_tree);
        await OkAsync("plan", "apply", plan, "--execute");
        var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Downloads/Rechnung_Strom.pdf"));
        _hook = (point, path) =>
        {
            if (point != PlanExecutionHooks.BeforeHold || path != Invoice) return;
            File.Move(Invoice, Path.Combine(_tree, PlanExecutor.HoldFolderName, $"plan-{plan}", $"action-{action}", "Downloads", "Rechnung_Strom.pdf"));
            throw new SimulatedCrash();
        };
        await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute");
        _hook = null;

        Directory.Move(_tree, _tree + ".right");
        Directory.CreateDirectory(_tree);
        await SfoAsync("plan", "undo", plan, "--execute");
        Directory.Delete(_tree, recursive: true);
        Directory.Move(_tree + ".right", _tree);

        await OkAsync("plan", "undo", plan, "--execute");
        Assert.Equal(tree, Snapshot(_tree));
    }

    /// <summary>
    /// A folder of the library is a link into the source: by its name the target lies in the library, in truth the copy
    /// would land in the source, and the only other copy would go to the hold folder of the same medium.
    /// </summary>
    [LinkFact(LinkNeed.DirectoryLink)]
    public async Task ATargetBehindALinkIntoTheSourceOrAProtectedPlace_IsRefused()
    {
        var plan = await ApprovedPlanAsync();
        var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Downloads/Rechnung_Strom.pdf")).ToString();
        var before = Snapshot(_tree);
        FileSystemLinks.DirectoryLink(Path.Combine(_library, "Quelle"), Path.Combine(_tree, "Privat"));
        FileSystemLinks.DirectoryLink(Path.Combine(_library, "Profil"), _profile);

        var source = await SfoAsync("plan", "set", plan, action, "--target", Path.Combine(_library, "Quelle", "Neu", "Rechnung.pdf"));
        Assert.Equal("plan_change_refused", source.ErrorCode());
        Assert.Contains("target_in_source", source.Stdout);
        var profile = await SfoAsync("plan", "set", plan, action, "--target", Path.Combine(_library, "Profil", "Rechnung.pdf"));
        Assert.Equal("plan_change_refused", profile.ErrorCode());
        Assert.Contains("target_protected", profile.Stdout);

        // The link can also appear after the confirmation: the run checks again.
        FileSystemLinks.DirectoryLink(Path.Combine(_library, "Dokumente"), Path.Combine(_tree, "Privat"));
        var run = (await SfoAsync("plan", "apply", plan, "--execute")).Result();
        Assert.Contains("target_in_source", Strings(Items(run).Single(i => Id(i).ToString() == action), "reasons"));
        Assert.Equal(before, Snapshot(_tree));
    }

    /// <summary>
    /// <c>Rechnung: Strom.pdf</c> is a stream of the file <c>Rechnung</c> on NTFS, <c>NUL</c> a device, and a dot at the end is
    /// dropped: the copy would not be found under the name the plan shows.
    /// </summary>
    [Theory]
    [InlineData("Dokumente/Rechnung: Strom.pdf")]
    [InlineData("Dokumente/Strom: 2026/Rechnung.pdf")]
    [InlineData("Dokumente/NUL")]
    [InlineData("Dokumente/con.pdf")]
    [InlineData("Dokumente/Strom./Rechnung.pdf")]
    [InlineData("Dokumente/Strom /Rechnung.pdf")]
    [InlineData("Dokumente/Rechnung?.pdf")]
    [InlineData("Dokumente/Rech\nnung.pdf")]
    public async Task ATargetNameTheFileSystemReadsAsAnother_IsRefused(string relative)
    {
        // Elsewhere all of these are names like any other.
        if (!OperatingSystem.IsWindows()) return;
        var plan = await ApprovedPlanAsync();
        var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Downloads/Rechnung_Strom.pdf")).ToString();
        var set = await SfoAsync("plan", "set", plan, action, "--target", relative);
        Assert.Equal("plan_change_refused", set.ErrorCode());
        Assert.Contains("target_name_invalid", set.Stdout);
    }

    /// <summary>A file of somebody else appears under the temporary name during a run: the copy fails, the file stays.</summary>
    [Fact]
    public async Task AForeignFileUnderTheTemporaryName_IsNotDeleted()
    {
        var plan = await ApprovedPlanAsync();
        var foreign = Path.Combine(_library, "Fotos", "Urlaub Kroatien 2021", "IMG_20210703_120000.jpg" + PlanExecutor.PartialSuffix);
        _hook = (point, path) =>
        {
            if (point == PlanExecutionHooks.Copied && path.EndsWith("IMG_20210703_100000.jpg", StringComparison.Ordinal))
                File.WriteAllText(foreign, "not from this run");
        };
        await SfoAsync("plan", "apply", plan, "--execute");
        _hook = null;
        Assert.Equal("not from this run", File.ReadAllText(foreign));
    }

    /// <summary>
    /// A copy of a run that was cut off is found by another plan, which gives its original away for good. When the first
    /// plan then fails and takes its copies back, this one stays: the second can bring its original back from nowhere else.
    /// </summary>
    [Fact]
    public async Task AFailedAction_KeepsACopyAnotherPlanReliesOn()
    {
        const string one = "Urlaub Kroatien 2021/IMG_20210703_100000.jpg", two = "Downloads/IMG_20230812_143512.jpg";
        string Full(string relative) => Path.Combine(_tree, relative.Replace('/', Path.DirectorySeparatorChar));
        File.Copy(Full(one), Full(two), overwrite: true);
        var shared = Path.Combine(_library, "Fotos", "Urlaub Kroatien 2021", "IMG_20210703_100000.jpg");
        var (job, _) = await PrepareAsync();
        async Task<string> PlanForAsync(string relative, string target)
        {
            var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
            var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == relative)).ToString();
            await OkAsync("plan", "set", plan, action, "--kind", "move", "--target", target);
            await OkAsync("plan", "approve", plan, "--action", action);
            return plan;
        }
        var first = await PlanForAsync("Urlaub Kroatien 2021", Path.GetDirectoryName(shared)!);
        var second = await PlanForAsync(two, shared);

        _hook = (point, _) =>
        {
            if (point == PlanExecutionHooks.Copied) throw new SimulatedCrash();
        };
        await SfoAsync("plan", "apply", first, "--execute");
        _hook = null;
        await OkAsync("plan", "apply", second, "--execute");
        await OkAsync("plan", "apply", second, "--remove-sources", "--execute");
        await OkAsync("plan", "purge", second, "--execute");

        _hook = (point, _) =>
        {
            if (point == PlanExecutionHooks.PartialWritten) throw new IOException("There is not enough space on the disk.");
        };
        var failed = await SfoAsync("plan", "apply", first, "--execute");
        _hook = null;
        Assert.Contains("io_error", failed.Stdout);
        Assert.True(File.Exists(shared));

        await OkAsync("plan", "undo", second, "--execute");
        Assert.Equal(Hash(Full(one)), Hash(Full(two)));
    }

    /// <summary>A second run would take the open step of the first for one that was cut off and remove its unfinished copy.</summary>
    [Fact]
    public async Task ASecondRun_WhileOneIsUnderWay_IsRefused_AndADryRunIsNot()
    {
        var plan = await ApprovedPlanAsync();
        string? second = null, dry = null;
        _hook = (point, _) =>
        {
            if (point != PlanExecutionHooks.PartialWritten || second is not null) return;
            second = Task.Run(() => SfoAsync("plan", "undo", plan, "--execute")).GetAwaiter().GetResult().Stdout;
            dry = Task.Run(() => SfoAsync("plan", "undo", plan)).GetAwaiter().GetResult().Stdout;
        };
        var first = await OkAsync("plan", "apply", plan, "--execute");
        _hook = null;

        Assert.All(Items(first), i => Assert.Equal("done", Str(i, "outcome")));
        Assert.Contains("\"plan_run_active\"", second);
        Assert.DoesNotContain("plan_run_active", dry);
        // Released with the end of the run.
        await OkAsync("plan", "undo", plan, "--execute");
    }

    /// <summary>A scan of a folder above the source finds its hold folder further down; what lies there is no content either.</summary>
    [Fact]
    public async Task AScanFromFurtherUp_LeavesTheHoldFolderOut()
    {
        var plan = await ApprovedPlanAsync();
        await OkAsync("plan", "apply", plan, "--execute");
        await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");

        var job = (await OkAsync("scan", _corpus)).GetProperty("job").GetProperty("id").GetInt64();
        Assert.NotEqual(0, await ScalarAsync($"SELECT COUNT(*) FROM file_nodes WHERE job_id = {job}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM file_nodes WHERE job_id = {job} AND full_path LIKE '%{PlanExecutor.HoldFolderName}%'"));
    }

    /// <summary>
    /// The same with a profile that scans dot-folders. A library that lists a held original would call its content backed up,
    /// and the last copy elsewhere could go before the purge removes the held one.
    /// </summary>
    [Fact]
    public async Task ALibraryScanFromFurtherUp_LeavesTheHoldFolderOut_AlsoWhenDotFoldersAreScanned()
    {
        var plan = await ApprovedPlanAsync();
        await OkAsync("plan", "apply", plan, "--execute");
        await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        var dot = Path.Combine(_tree, ".notes", "note.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(dot)!);
        File.WriteAllText(dot, "a note");
        var rules = Path.Combine(_dir, "rules.json");
        File.WriteAllText(rules, """{ "schema_version": 1, "name": "all", "skip_hidden": false }""");

        var job = (await OkAsync("scan", _corpus, "--role", "library", "--rules", rules)).GetProperty("job").GetProperty("id").GetInt64();
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM file_nodes WHERE job_id = {job} AND name = 'note.txt'"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM file_nodes WHERE job_id = {job} AND full_path LIKE '%{PlanExecutor.HoldFolderName}%'"));
    }

    /// <summary>
    /// <c>A.jpg</c> beside <c>a.jpg</c>, as in a WSL folder: at the target they would be one file. That action is left alone,
    /// and the others of the plan run; until 02.01.2027 the whole run ended with an internal message.
    /// </summary>
    [Theory]
    [InlineData("move")]
    [InlineData("discard")]
    public async Task TwoNamesThatDifferOnlyInCase_LeaveTheirFolderAlone_AndTheOthersRun(string kind)
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere they are two files everywhere
        var folder = Path.Combine(_tree, "Urlaub Kroatien 2021");
        foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
        if (!CaseSensitive(folder)) return; // the switch needs NTFS and the WSL part of Windows
        foreach (var name in new[] { "IMG_20210703_100000.jpg", "img_20210703_100000.jpg", "IMG_20210703_120000.jpg" })
            File.WriteAllText(Path.Combine(folder, name), name + new string('x', 2000));
        var before = Snapshot(folder);
        var plan = await ApprovedPlanAsync();
        var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Urlaub Kroatien 2021")).ToString();
        if (kind == "discard")
        {
            await OkAsync("plan", "set", plan, action, "--kind", kind);
            await OkAsync("plan", "approve", plan, "--action", action);
        }

        var apply = (await SfoAsync("plan", "apply", plan, "--execute")).Result();
        var remove = (await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute")).Result();

        Assert.Contains("name_not_readable", Strings(Items(apply).Single(i => Id(i).ToString() == action), "reasons"));
        Assert.Equal(3, Items(remove).Count(i => Str(i, "outcome") == "done"));
        Assert.Equal(before, Snapshot(folder));
    }

    private static bool CaseSensitive(string folder)
    {
        using var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil", ["file", "setCaseSensitiveInfo", folder, "enable"])
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        run.WaitForExit();
        return run.ExitCode == 0;
    }

    /// <summary>The name of an export is a file of the person: it is never replaced. An earlier export is.</summary>
    [Fact]
    public async Task Export_ReplacesAnEarlierExport_ButNoOtherFile()
    {
        var (job, _) = await PrepareAsync();
        var csv = Path.Combine(_dir, "liste.csv");
        File.WriteAllText(csv, "my;own;list");
        Assert.Equal("output_exists", (await SfoAsync("export", job, "--csv", csv)).ErrorCode());
        Assert.Equal("my;own;list", File.ReadAllText(csv));
        File.Delete(csv);
        await OkAsync("export", job, "--csv", csv);
        await OkAsync("export", job, "--csv", csv);

        foreach (var name in new[] { "job.json", "files.jsonl" })
        {
            var folder = Path.Combine(_dir, "export-" + name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), """{ "title": "engineer" }""");
            Assert.Equal("output_exists", (await SfoAsync("export", job, "--format", "jsonl", "--out", folder)).ErrorCode());
            Assert.Equal("""{ "title": "engineer" }""", File.ReadAllText(Path.Combine(folder, name)));
            Assert.Single(Directory.GetFiles(folder));
        }
        var fresh = Path.Combine(_dir, "export");
        await OkAsync("export", job, "--format", "jsonl", "--out", fresh);
        await OkAsync("export", job, "--format", "jsonl", "--out", fresh);
    }
}
