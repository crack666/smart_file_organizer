using SmartFileOrganizer.Application.Plans;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>Findings of the deep check of 23.12.2026 (https://github.com/crack666/smart_file_organizer/issues/151).</summary>
public partial class PlanApplyCommandTests
{
    private string Held(string plan, string name) => Directory
        .GetFiles(Path.Combine(_tree, PlanExecutor.HoldFolderName, $"plan-{plan}"), "*", SearchOption.AllDirectories)
        .Single(f => Path.GetFileName(f) == name);

    [Fact]
    public async Task Purge_RemovesAReadOnlyOriginal()
    {
        var plan = await ApprovedPlanAsync();
        File.SetAttributes(Path.Combine(_tree, "Downloads", "Rechnung_Strom.pdf"), FileAttributes.ReadOnly);
        await OkAsync("plan", "apply", plan, "--execute");
        await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        var held = Held(plan, "Rechnung_Strom.pdf");
        if (OperatingSystem.IsWindows()) Assert.True(File.GetAttributes(held).HasFlag(FileAttributes.ReadOnly));

        var purged = await OkAsync("plan", "purge", plan, "--execute");
        Assert.All(Items(purged), i => Assert.Equal("done", Str(i, "outcome")));
        Assert.False(File.Exists(held));
    }

    /// <summary>The disk is full in the middle of copying a purged original back: no half file stays, and the next undo works.</summary>
    [Fact]
    public async Task UndoAfterPurge_ThatFailsWhileCopyingBack_LeavesNoPartialFile()
    {
        var plan = await ApprovedPlanAsync();
        var tree = Snapshot(_tree);
        await OkAsync("plan", "apply", plan, "--execute");
        await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        await OkAsync("plan", "purge", plan, "--execute");

        _hook = (point, _) =>
        {
            if (point == PlanExecutionHooks.PartialWritten) throw new IOException("There is not enough space on the disk.");
        };
        await SfoAsync("plan", "undo", plan, "--execute");
        _hook = null;
        Assert.Empty(Directory.GetFiles(_tree, "*" + PlanExecutor.PartialSuffix, SearchOption.AllDirectories));
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM plan_steps WHERE state = 'started'"));

        await OkAsync("plan", "undo", plan, "--execute");
        Assert.Equal(tree, Snapshot(_tree));
    }

    /// <summary>"sfo plan keep-source" while step 2 runs: what is still in its place stays there.</summary>
    [Fact]
    public async Task KeepSource_SetDuringStepTwo_StopsBeforeTheNextOriginal()
    {
        var plan = await ApprovedPlanAsync();
        await OkAsync("plan", "apply", plan, "--execute");
        var holds = 0;
        _hook = (point, _) =>
        {
            if (point == PlanExecutionHooks.BeforeHold && ++holds == 1) Scalar("UPDATE scan_jobs SET keep_source = 1; SELECT 0");
        };
        var run = (await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute")).Result();
        _hook = null;

        Assert.Equal(1, holds);
        Assert.Contains(Items(run), i => Strings(i, "reasons").Contains("keep_source"));
        Assert.Single(Directory.GetFiles(Path.Combine(_tree, PlanExecutor.HoldFolderName), "*", SearchOption.AllDirectories));
        // Allowed again, the next run takes the rest; nothing was lost or marked failed.
        Scalar("UPDATE scan_jobs SET keep_source = 0; SELECT 0");
        var rest = await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        Assert.All(Items(rest), i => Assert.Equal("executed", Str(i, "state")));
        Assert.Equal(6, Directory.GetFiles(Path.Combine(_tree, PlanExecutor.HoldFolderName), "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>
    /// Two plans filed the same content at the same place; the second found it there and gave its original away for good. Taking
    /// back the first must leave the file at the target, the only thing the second can bring its original back from.
    /// </summary>
    [Fact]
    public async Task Undo_KeepsACopyAnotherPlanReliesOn()
    {
        const string one = "Downloads/IMG_20230812_143012.jpg", two = "Downloads/IMG_20230812_143512.jpg";
        var twoPath = Path.Combine(_tree, two.Replace('/', Path.DirectorySeparatorChar));
        File.Copy(Path.Combine(_tree, one.Replace('/', Path.DirectorySeparatorChar)), twoPath, overwrite: true);
        var (job, _) = await PrepareAsync();
        var shared = Path.Combine(_library, "Fotos", "gemeinsam.jpg");
        async Task<(string Plan, string Action)> PlanForAsync(string relative)
        {
            var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
            var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == relative)).ToString();
            await OkAsync("plan", "set", plan, action, "--kind", "move", "--target", shared);
            await OkAsync("plan", "approve", plan, "--action", action);
            return (plan, action);
        }
        var first = await PlanForAsync(one);
        var second = await PlanForAsync(two);
        foreach (var (plan, _) in new[] { first, second })
        {
            var copied = await OkAsync("plan", "apply", plan, "--execute");
            Assert.Equal("done", Str(Assert.Single(Items(copied)), "outcome"));
            await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        }
        await OkAsync("plan", "purge", second.Plan, "--execute");

        var dry = await SfoAsync("plan", "undo", first.Plan);
        Assert.Contains("target_in_use", dry.Stdout);
        var undone = await SfoAsync("plan", "undo", first.Plan, "--execute");
        Assert.Contains("target_in_use", undone.Stdout);
        Assert.True(File.Exists(shared));
        Assert.True(File.Exists(Path.Combine(_tree, one.Replace('/', Path.DirectorySeparatorChar))));

        await OkAsync("plan", "undo", second.Plan, "--execute");
        Assert.True(File.Exists(twoPath));
        // Nobody relies on it any more: now the first plan takes its copy back.
        await OkAsync("plan", "undo", first.Plan, "--execute");
        Assert.False(File.Exists(shared));
    }

    /// <summary>
    /// Windows drops a dot or space at the end of a name, so <c>Tag 1.\bild.jpg</c> is read, and would be taken away, as
    /// <c>Tag 1\bild.jpg</c>. Same size and time: only the name tells them apart, so such a source is left alone.
    /// </summary>
    [Fact]
    public async Task ANameWindowsReadsAsAnother_IsLeftAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        var holiday = Path.Combine(_tree, "Urlaub Kroatien 2021");
        string Long(string folder) => @"\\?\" + Path.Combine(holiday, folder, "bild.jpg");
        foreach (var (folder, content) in new[] { ("Tag 1", "first day"), ("Tag 1.", "other day") })
        {
            Directory.CreateDirectory(@"\\?\" + Path.Combine(holiday, folder));
            File.WriteAllText(Long(folder), content);
            File.SetLastWriteTimeUtc(Long(folder), new DateTime(2021, 7, 3, 4, 5, 6, DateTimeKind.Utc));
        }
        try
        {
            var (job, _) = await PrepareAsync();
            var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
            var action = Id((await ActionsAsync(plan)).Single(a => Str(a, "relative_path") == "Urlaub Kroatien 2021")).ToString();
            await OkAsync("plan", "set", plan, action, "--kind", "discard");
            await OkAsync("plan", "approve", plan, "--action", action);
            var run = (await SfoAsync("plan", "apply", plan, "--execute", "--action", action)).Result();
            await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute", "--action", action);

            Assert.Contains("name_not_readable", Strings(Assert.Single(Items(run)), "reasons"));
            Assert.Equal("first day", File.ReadAllText(Long("Tag 1")));
            Assert.Equal("other day", File.ReadAllText(Long("Tag 1.")));
        }
        finally
        {
            File.Delete(Long("Tag 1."));
            Directory.Delete(@"\\?\" + Path.Combine(holiday, "Tag 1."));
        }
    }

    private long Scalar(string sql)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
