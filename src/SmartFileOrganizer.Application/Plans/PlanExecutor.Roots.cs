using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Models;

namespace SmartFileOrganizer.Application.Plans;

/// <summary>
/// Whether the folders a run works in can be read (https://github.com/crack666/smart_file_organizer/issues/148): the root
/// of the source and the root of every library the run touches. A share that is not connected looks, file by file, like
/// files that are gone; so the roots are read before the first action, and again whenever an action would be passed over
/// or fail. When a root is away the run stops: the action keeps its state, a step begun stays <c>started</c>, and the next
/// run settles it as after a crash.
/// </summary>
public sealed partial class PlanExecutor
{
    // ------------------------------------------------------------------ the paths a run touches in the libraries

    private static IEnumerable<string?> ApplyTargets(RunState run, PlanAction a) =>
        a.State == PlanActionState.Approved && a.Kind != PlanActionKind.Discard ? [a.TargetPath] : [];

    private static IEnumerable<string?> RemoveTargets(RunState run, PlanAction a) =>
        a.State == PlanActionState.Verified && a.Kind != PlanActionKind.Discard ? [a.TargetPath] : [];

    /// <summary>Copies and folders to take away, and copies a purged original comes back from. An original that is still
    /// held comes back without its library, so a library that is lost for good does not lock it in.</summary>
    private static IEnumerable<string?> UndoTargets(RunState run, PlanAction a) =>
        a.State == PlanActionState.Undone
            ? []
            : run.LiveCopies(a.Id).Where(s => s.Kind == PlanStepKind.Copy).Select(s => s.TargetPath)
                .Concat(run.MadeFolders(a.Id).Select(s => s.SourcePath))
                .Concat(run.Steps.Where(s => s.ActionId == a.Id && s.Kind == PlanStepKind.Hold && s.State == PlanStepState.Done
                                             && run.ActiveHold(a.Id, s.SourcePath)?.Id == s.Id && run.Purged(s)).Select(s => s.TargetPath))
                .Concat(run.Steps.Where(s => s.ActionId == a.Id && s.State == PlanStepState.Started).SelectMany(LibraryPaths));

    private static IEnumerable<string?> PurgeTargets(RunState run, PlanAction a) => HeldSteps(run, a.Id).Select(s => s.TargetPath);

    private static IEnumerable<string?> LibraryPaths(PlanStep s) => [s.TargetPath, s.Kind == PlanStepKind.MakeFolder ? s.SourcePath : null];

    // ------------------------------------------------------------------ checks

    /// <summary>Before the first action, and before a cut-off run is settled: every root the run works in can be read.</summary>
    private void EnsureReachableBeforeRun(RunState run, Func<RunState, PlanAction, IEnumerable<string?>> targets)
    {
        foreach (var a in run.Actions.Where(run.Selected))
            run.Targets[a.Id] = targets(run, a).OfType<string>().Distinct(PathComparer).ToList();
        if (_plans.UnreadableRoots(run.Job, run.Libraries, run.Targets.Values.SelectMany(t => t)) is { Count: > 0 } away)
            throw new PlanException(PlanFailure.RootUnreachable,
                $"Cannot read {PlanService.Describe(away)}. Nothing was done and no action changed; connect it and run the command again.");
    }

    /// <summary>Throws when the source, or a library <paramref name="actionId"/> works in, cannot be read any more.</summary>
    private void EnsureReachable(RunState run, long? actionId = null)
    {
        var targets = actionId is { } id && run.Targets.TryGetValue(id, out var t) ? t : [];
        if (_plans.UnreadableRoots(run.Job, run.Libraries, targets) is { Count: > 0 } away)
            throw new PlanException(PlanFailure.RootUnreachable,
                $"Cannot read {PlanService.Describe(away)} any more"
                + (actionId is null ? "." : $"; stopped at action {actionId}, which keeps its state."));
    }

    /// <summary>A refusal of the file system in the middle of <paramref name="work"/> that comes from a root that is away.</summary>
    private async Task<T> WatchAsync<T>(RunState run, long? actionId, Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EnsureReachable(run, actionId);
            throw;
        }
    }

    /// <summary>Runs the actions; when a root goes away in the middle, the failure carries the report of what was done.</summary>
    private static async Task<PlanRunReport> StoppableAsync(
        RunState run, string mode, List<PlanRunItem> items, IEnumerable<string> emptied, Func<Task<PlanRunReport>> work)
    {
        try
        {
            return await work();
        }
        catch (PlanException ex) when (ex.Failure == PlanFailure.RootUnreachable)
        {
            throw new PlanException(ex.Failure,
                $"{ex.Message} {items.Count} actions came before it, see items. Connect it and run the command again: it goes on from there.",
                report: Report(run, mode, items, emptied.ToList()));
        }
    }
}
