using System.Text.Json;
using SmartFileOrganizer.Application.Library;
using SmartFileOrganizer.Application.Plans;
using SmartFileOrganizer.Cli.Contract;
using SmartFileOrganizer.Domain.Interfaces;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// A source or library that cannot be read (https://github.com/crack666/smart_file_organizer/issues/148) against a single
/// file that is gone. A share that is not connected is played by renaming the folder of the test away.
/// </summary>
public partial class PlanApplyCommandTests
{
    private Action<string>? _onProbe;

    [Theory]
    [InlineData("source", "apply")]
    [InlineData("library", "apply")]
    [InlineData("source", "apply", "--remove-sources")]
    [InlineData("library", "apply", "--remove-sources")]
    [InlineData("source", "undo")]
    [InlineData("library", "undo")]
    [InlineData("source", "purge")]
    [InlineData("library", "purge")]
    public async Task ARootThatIsAway_StopsTheRunBeforeItsFirstAction_AndNothingChanges(string away, params string[] command)
    {
        var plan = await ApprovedPlanAsync();
        await BringToAsync(plan, command);
        var tree = Snapshot(_tree);
        var library = Snapshot(_library);
        var states = await StatesAsync(plan);
        var steps = await JournalAsync();

        foreach (var execute in new[] { false, true })
        {
            Run run;
            using (Away(away == "source" ? _tree : _library))
                run = await SfoAsync(["plan", command[0], plan, .. command[1..], .. execute ? new[] { "--execute" } : []]);
            Assert.Equal(ExitCodes.Failure, run.ExitCode);
            Assert.Equal("root_unreachable", run.ErrorCode());
            using var doc = JsonDocument.Parse(run.Stdout);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains(away + " ", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
            Assert.Equal(states, await StatesAsync(plan));
            Assert.Equal(steps, await JournalAsync());
        }
        Assert.Equal(tree, Snapshot(_tree));
        Assert.Equal(library, Snapshot(_library));

        // Connected again, the same command does its work.
        await OkAsync(["plan", command[0], plan, .. command[1..], "--execute"]);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("apply", "--remove-sources")]
    [InlineData("undo")]
    [InlineData("purge")]
    public async Task ALibraryLostRightAfterTheCheck_FailsNoAction_AndTheNextRunFinishes(params string[] command)
    {
        var plan = await ApprovedPlanAsync();
        var tree = Snapshot(_tree);
        var library = Snapshot(_library);
        await BringToAsync(plan, command);
        var states = await StatesAsync(plan);

        var lost = _library + ".away";
        _onProbe = root =>
        {
            if (root != _library) return;
            _onProbe = null;
            Directory.Move(_library, lost);
        };
        var run = await SfoAsync(["plan", command[0], plan, .. command[1..], "--execute"]);
        Assert.Null(_onProbe);
        Assert.Equal("root_unreachable", run.ErrorCode());
        Assert.Empty(Items(run.Result()));
        Assert.Equal(states, await StatesAsync(plan));
        Assert.False(Directory.Exists(_library));

        Directory.Move(lost, _library);
        await OkAsync(["plan", command[0], plan, .. command[1..], "--execute"]);
        if (command[0] != "undo") await OkAsync("plan", "undo", plan, "--execute");
        Assert.Equal(tree, Snapshot(_tree));
        Assert.Equal(library, Snapshot(_library));
    }

    [Fact]
    public async Task ALibraryLostDuringACopy_ReportsWhatWasDone_AndTheNextRunRemovesTheUnfinishedCopyAndGoesOn()
    {
        var plan = await ApprovedPlanAsync();
        var tree = Snapshot(_tree);
        var lost = _library + ".away";
        var copies = 0;
        // The last of the six files: every action before it is done by then.
        _hook = (point, _) =>
        {
            if (point == PlanExecutionHooks.PartialWritten && ++copies == 6) Directory.Move(_library, lost);
        };
        var run = await SfoAsync("plan", "apply", plan, "--execute");
        _hook = null;
        Assert.Equal(ExitCodes.Failure, run.ExitCode);
        Assert.Equal("root_unreachable", run.ErrorCode());
        Assert.Equal(3, Items(run.Result()).Count);
        Assert.All(Items(run.Result()), i => Assert.Equal("done", Str(i, "outcome")));
        var states = await StatesAsync(plan);
        Assert.Equal(3, states.Count(s => s.EndsWith("verified", StringComparison.Ordinal)));
        Assert.Single(states, s => s.EndsWith("approved", StringComparison.Ordinal));
        Assert.Single(Directory.GetFiles(lost, "*" + PlanExecutor.PartialSuffix, SearchOption.AllDirectories));

        Directory.Move(lost, _library);
        var next = await OkAsync("plan", "apply", plan, "--execute");
        Assert.Equal("done", Str(Assert.Single(Items(next)), "outcome"));
        Assert.Empty(Directory.GetFiles(_library, "*" + PlanExecutor.PartialSuffix, SearchOption.AllDirectories));
        Assert.Equal(tree, Snapshot(_tree));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ASourceLostWhileOriginalsGo_FailsNoAction_AndTheNextRunFinishes(int atHold)
    {
        var plan = await ApprovedPlanAsync();
        var tree = Snapshot(_tree);
        await OkAsync("plan", "apply", plan, "--execute");
        var lost = _tree + ".away";
        var holds = 0;
        _hook = (point, _) =>
        {
            if (point == PlanExecutionHooks.BeforeHold && ++holds == atHold) Directory.Move(_tree, lost);
        };
        var run = await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute");
        _hook = null;
        Assert.Equal("root_unreachable", run.ErrorCode());
        Assert.DoesNotContain(await StatesAsync(plan), s => s.EndsWith("failed", StringComparison.Ordinal));

        Directory.Move(lost, _tree);
        AssertEveryOriginalIsSomewhere(tree);
        var next = await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
        Assert.All(Items(next), i => Assert.Equal("executed", Str(i, "state")));
        await OkAsync("plan", "undo", plan, "--execute");
        Assert.Equal(tree, Snapshot(_tree));
    }

    [Fact]
    public async Task ASingleFileThatIsGone_StaysSourceMissing_AndTheOthersRun()
    {
        var plan = await ApprovedPlanAsync();
        File.Delete(Path.Combine(_tree, "Downloads", "Rechnung_Strom.pdf"));

        foreach (var run in new[] { await OkAsync("plan", "apply", plan), await OkAsync("plan", "apply", plan, "--execute") })
        {
            var gone = Items(run).Single(i => Str(i, "outcome") == "skipped");
            Assert.Equal(["source_missing"], Strings(gone, "reasons"));
            Assert.Equal("approved", Str(gone, "state"));
            Assert.Equal(3, Items(run).Count(i => Str(i, "outcome") is "would_run" or "done"));
        }

        // In step 2 the same: the action fails with its reason, the others go on.
        File.Delete(Path.Combine(_tree, "Downloads", "IMG_20230812_143012.jpg"));
        var step2 = await SfoAsync("plan", "apply", plan, "--remove-sources", "--execute");
        Assert.Equal("plan_run_incomplete", step2.ErrorCode());
        Assert.Equal(["source_missing"], Strings(Items(step2.Result()).Single(i => Str(i, "outcome") == "failed"), "reasons"));
    }

    [Fact]
    public async Task AHeldOriginalWithoutACopyOfItsOwn_ComesBack_WithoutItsLibrary()
    {
        var (plan, invoice, _) = await DeleteSourcePlanAsync(link: false);
        var tree = Snapshot(_tree);
        await OkAsync("plan", "apply", plan, "--execute", "--action", invoice);
        await OkAsync("plan", "apply", plan, "--remove-sources", "--execute", "--action", invoice);

        // The undo needs only the hold folder; a library that is lost for good does not lock the original in.
        using (Away(_library))
            Assert.Equal("undone", Str(Items(await OkAsync("plan", "undo", plan, "--execute")).Single(), "state"));
        Assert.Equal(tree, Snapshot(_tree));
    }

    [Fact]
    public async Task Approve_NamesTheRootsThatAreAway()
    {
        var (job, _) = await PrepareAsync();
        var plan = (await OkAsync("plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        JsonElement approved;
        using (Away(_tree))
        using (Away(_library))
            approved = await OkAsync("plan", "approve", plan, "--all");
        Assert.Equal(4, approved.GetProperty("changed").GetArrayLength());
        Assert.Equal([_tree, _library], approved.GetProperty("unreachable").EnumerateArray().Select(u => Str(u, "root_path")));

        Assert.Empty((await OkAsync("plan", "approve", plan, "--all")).GetProperty("unreachable").EnumerateArray());
        using (Away(_tree))
            Assert.Empty((await OkAsync("plan", "reject", plan, "--all")).GetProperty("unreachable").EnumerateArray());
    }

    /// <summary>Brings an approved plan to where <paramref name="command"/> has something to do.</summary>
    private async Task BringToAsync(string plan, string[] command)
    {
        if (command is ["apply"]) return;
        await OkAsync("plan", "apply", plan, "--execute");
        if (command[0] != "apply") await OkAsync("plan", "apply", plan, "--remove-sources", "--execute");
    }

    private async Task<List<string>> StatesAsync(string plan) =>
        (await ActionsAsync(plan)).Select(a => $"{Id(a)} {Str(a, "state")}").ToList();

    private async Task<(long Steps, long Open)> JournalAsync() =>
        (await ScalarAsync("SELECT COUNT(*) FROM plan_steps"), await ScalarAsync("SELECT COUNT(*) FROM plan_steps WHERE state = 'started'"));

    private static Restore Away(string root)
    {
        Directory.Move(root, root + ".away");
        return new Restore(root);
    }

    private sealed class Restore(string root) : IDisposable
    {
        public void Dispose() => Directory.Move(root + ".away", root);
    }

    /// <summary>The probe of the product; a test can take a root away right after it was found readable.</summary>
    private sealed class WatchedProbe(Action<string> after) : ILibraryRootProbe
    {
        public string? Problem(string root)
        {
            var problem = FileSystemLibraryRootProbe.Instance.Problem(root);
            after(root);
            return problem;
        }
    }
}
