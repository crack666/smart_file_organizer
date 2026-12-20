using SmartFileOrganizer.Application.Findings;
using SmartFileOrganizer.Application.Sensitivity;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Models;

namespace SmartFileOrganizer.Application.Plans;

/// <summary>Options of <see cref="PlanService.AddAsync"/>; at least one of the two groups is named.</summary>
/// <param name="BackedUp">Files a library of the plan holds with the same content.</param>
/// <param name="Disposable">Files the findings count as disposable, at least <c>likely</c>.</param>
/// <param name="Under">Only files at or below this folder (full, or relative to the job root); null for the whole source.</param>
public sealed record PlanAddOptions(bool BackedUp, bool Disposable, string? Under = null);

/// <summary>A file of the named groups that got no action, and why: an <see cref="PlanAddSkip"/> or <see cref="PlanProblem"/> code.</summary>
public sealed record PlanAddSkipped(string RelativePath, IReadOnlyList<string> Reasons);

/// <summary>What <see cref="PlanService.AddAsync"/> did.</summary>
public sealed record PlanAddResult(PlanState State, IReadOnlyList<PlanAction> Added, IReadOnlyList<PlanAddSkipped> Skipped);

public sealed partial class PlanService
{
    /// <summary>
    /// Adds files no accepted finding covers to a stored plan, as proposals
    /// (https://github.com/crack666/smart_file_organizer/issues/136): what a library holds with the same content becomes
    /// <c>delete_source</c> with the place in the library as target, what is disposable <c>discard</c>. A disposable file
    /// a library holds becomes <c>delete_source</c> too, so that its copy is read before it goes. Left out, with the reason:
    /// a marked file, a file an action of the plan covers, a file or library copy that is gone, a disposable file
    /// nobody is sure about, an action the checks refuse, and a folder judged one whole (<c>unit</c>, <c>system</c>)
    /// unless all of it goes: a program without some of its files is broken. Changes no file; the actions are
    /// confirmed, carried out and taken back like every other.
    /// </summary>
    public async Task<PlanAddResult> AddAsync(long planId, PlanAddOptions options, PlanActionOrigin origin, CancellationToken ct = default)
    {
        if (origin is not (PlanActionOrigin.Human or PlanActionOrigin.Agent))
            throw new ArgumentException("Only a person (human) or a steering agent (agent) changes a plan.", nameof(origin));
        if (!options.BackedUp && !options.Disposable)
            throw new ArgumentException("Name what to add: backed-up files, disposable files or both.", nameof(options));

        var (plan, job, libraries, actions, ctx) = await LoadAsync(planId, ct);
        var set = libraries.Count > 0
            ? (await LibraryComparisonSet.LoadAsync(_comparisons, job.Id, libraries.Select(l => l.Id).ToList(), ct)).Set
            : null;
        if (options.BackedUp && set is null)
            throw new PlanException(PlanFailure.LibraryInvalid,
                $"Plan {planId} has no library its source was compared with, so nothing is known to be backed up (sfo compare, then sfo plan create).");

        var (_, values) = await _findings.ComputeValuesAsync(job.Id, set?.LibraryJobIds, ct);
        var directories = (await _read.GetDirectoriesAsync(job.Id, ct)).ToDictionary(d => d.FullPath, StringComparer.Ordinal);
        var under = options.Under is { Length: > 0 } u ? (Path.IsPathRooted(u) ? u : PlanChecks.Join(job.RootPath, u)) : null;
        var covered = new Covered(actions, job.RootPath);
        var now = _time.GetUtcNow().UtcDateTime;

        var added = new List<(PlanAction Action, string? Whole)>();
        var skipped = new List<PlanAddSkipped>();
        var stays = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in values.OrderBy(v => v.File.FullPath, StringComparer.Ordinal))
        {
            var file = row.File;
            var whole = WholeOf(file.ParentPath, directories);
            var cover = covered.Of(file.FullPath);
            var match = set is not null && set.Rows.TryGetValue(file.Id, out var r) && r.State == ContentState.BackedUp
                        && r.MatchPath is not null && ctx.BackedUp.Contains(file.FullPath) ? r : null;
            var disposable = options.Disposable && row.Value.Worth == FileWorth.Disposable;
            if (!(options.BackedUp && match is not null || disposable) || under is not null && !PlanChecks.IsAtOrBelow(file.FullPath, under))
            {
                if (whole is not null && Stays(cover)) stays.Add(whole);
                continue;
            }

            var a = new PlanAction
            {
                FindingKey = match is not null ? PlanAction.AddedBackedUpKey : PlanAction.AddedDisposableKey,
                FindingKind = null,
                Unit = match is not null ? "Files a library holds already with the same content" : "Disposable files",
                SourceKind = PlanSourceKind.File,
                SourcePath = file.FullPath,
                RelativePath = FindingRules.Rel(file.RelativePath),
                FileNodeId = file.Id,
                Files = 1,
                Bytes = file.Size,
                Kind = match is not null ? PlanActionKind.DeleteSource : PlanActionKind.Discard,
                Recommended = match is not null ? PlanActionKind.DeleteSource : PlanActionKind.Discard,
                TargetPath = match?.MatchPath,
                LibraryJobId = match?.MatchJobId,
                Reason = match is not null
                    ? "The library holds the same content already, so this copy can go."
                    : $"Disposable ({row.Value.Certainty.ToCode()}, basis: {row.Value.Basis}).",
                Note = match is not null
                    ? "The same content lies in the library at the target; the execution step reads both files again before it removes anything."
                    : "No copy of it is known in a library: once the hold folder is emptied it is gone.",
                Origin = origin,
                UpdatedAt = now
            };
            IReadOnlyList<string> why =
                SensitiveOutputGuard.IsSensitive(file) ? [PlanAddSkip.Sensitive.ToCode()]
                : cover is not null ? [PlanAddSkip.InPlan.ToCode()]
                : match is null && !FindingRules.IsSure(row.Value.Certainty) ? [PlanAddSkip.Unsure.ToCode()]
                : !File.Exists(file.FullPath) ? [PlanAddSkip.SourceMissing.ToCode()]
                : match is not null && !File.Exists(match.MatchPath) ? [PlanAddSkip.TargetMissing.ToCode()]
                : PlanChecks.Check(a, ctx, _ => false).Select(p => p.ToCode()).ToList();
            if (why.Count == 0)
            {
                added.Add((a, whole));
                continue;
            }
            skipped.Add(new PlanAddSkipped(a.RelativePath, why));
            if (whole is not null && Stays(cover)) stays.Add(whole);
        }

        foreach (var (a, whole) in added)
            if (whole is not null && stays.Contains(whole))
                skipped.Add(new PlanAddSkipped(a.RelativePath, [PlanAddSkip.PartOfWhole.ToCode()]));
        var taken = added.Where(x => x.Whole is null || !stays.Contains(x.Whole)).Select(x => x.Action).ToList();

        await _plans.AddActionsAsync(planId, taken, ct);
        return new PlanAddResult(Status(plan, job, libraries, [.. actions, .. taken], ctx), taken,
            skipped.OrderBy(s => s.RelativePath, StringComparer.Ordinal).ToList());
    }

    /// <summary>Whether a file stays where it is under the action that covers it: without one, with <c>leave</c>, and with <c>copy</c>, which keeps the original.</summary>
    private static bool Stays(PlanActionKind? cover) => cover is not { } kind || !PlanChecks.RemovesSource(kind);

    /// <summary>The topmost folder at or above <paramref name="folder"/> judged one whole (<c>unit</c>, <c>system</c>); null for none.</summary>
    private static string? WholeOf(string folder, IReadOnlyDictionary<string, DirectoryReadRow> directories)
    {
        string? whole = null;
        for (var p = folder; directories.TryGetValue(p, out var d); p = d.ParentPath)
        {
            if (FindingRules.IsWholeVerdict(d.Verdict)) whole = d.FullPath;
            if (d.ParentPath == p) break;
        }
        return whole;
    }

    /// <summary>
    /// Which files the actions of a plan are about: the file itself, or a folder above it. The one <c>leave</c> the rules
    /// write for a finding with nothing to do names a folder only to say where, so it covers no file until someone decides it.
    /// </summary>
    private sealed class Covered
    {
        private readonly Dictionary<string, PlanActionKind> _sources = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _root;

        public Covered(IReadOnlyList<PlanAction> actions, string root)
        {
            _root = PlanChecks.Normalize(root);
            foreach (var a in actions)
            {
                if (a is { SourceKind: PlanSourceKind.Folder, Kind: PlanActionKind.Leave, Origin: PlanActionOrigin.Rule, State: PlanActionState.Proposed, Sensitive: false, DirectoryNodeId: null })
                    continue;
                _sources[PlanChecks.Normalize(a.SourcePath)] = a.State == PlanActionState.Rejected ? PlanActionKind.Leave : a.Kind;
            }
        }

        /// <summary>The kind of the action that covers the file (<c>leave</c> for a rejected one); null for none.</summary>
        public PlanActionKind? Of(string file)
        {
            for (var p = PlanChecks.Normalize(file); p is not null; p = Path.GetDirectoryName(p))
            {
                if (_sources.TryGetValue(p, out var kind)) return kind;
                if (string.Equals(p, _root, StringComparison.OrdinalIgnoreCase)) break;
            }
            return null;
        }
    }
}
