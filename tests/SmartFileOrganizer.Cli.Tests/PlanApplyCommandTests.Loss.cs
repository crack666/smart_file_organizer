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
}
