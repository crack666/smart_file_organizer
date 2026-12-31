using System.CommandLine;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SmartFileOrganizer.Application.Findings;
using SmartFileOrganizer.Application.Plans;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Cli.Contract;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Interfaces;

namespace SmartFileOrganizer.Cli.Commands;

/// <summary>
/// <c>sfo plan</c> (https://github.com/crack666/smart_file_organizer/issues/11): a plan from the accepted findings of a
/// source, to read, change and confirm action by action. Only <c>apply</c>, <c>undo</c> and <c>purge</c> with
/// <c>--execute</c> change files (https://github.com/crack666/smart_file_organizer/issues/12).
/// </summary>
public static class PlanCommand
{
    public sealed record ActionView(
        long Id,
        string FindingKey,
        string FindingKind,
        string Unit,
        string SourceKind,
        string SourcePath,
        string RelativePath,
        long Files,
        long Bytes,
        string Kind,
        string Recommended,
        string? Target,
        long? LibraryJobId,
        string Reason,
        string? Note,
        string Origin,
        string State,
        bool Sensitive,
        bool SingleDecision,
        bool IntoManagedArea,
        IReadOnlyList<string> Problems,
        string? DecidedBy,
        DateTime? DecidedAt)
    {
        public static ActionView From(PlanActionStatus s)
        {
            var a = s.Action;
            return new ActionView(a.Id, a.FindingKey, a.FindingKindCode, a.Unit, a.SourceKind.ToCode(), a.SourcePath,
                a.RelativePath, a.Files, a.Bytes, a.Kind.ToCode(), a.Recommended.ToCode(), a.TargetPath, a.LibraryJobId,
                a.Reason, a.Note, a.Origin.ToCode(), a.State.ToCode(), a.Sensitive, a.SingleDecision, s.IntoManagedArea,
                s.Problems.Select(p => p.ToCode()).ToList(), a.DecidedBy.ToCode(), a.DecidedAt);
        }

        public string ToLine() =>
            $"  {Id,5} {State,-9} {Kind,-13} {RelativePath}"
            // discard writes nothing anywhere; a target it still carries is not where the file goes.
            + (Kind == "discard" ? " -> hold folder, no copy" : Target is { } t ? $" -> {t}" : string.Empty)
            + (Sensitive ? " [sensitive, one by one]" : string.Empty)
            + (IntoManagedArea ? " [into managed area]" : string.Empty)
            + (Problems.Count > 0 ? $" [problems: {string.Join(", ", Problems)}]" : string.Empty);
    }

    public sealed record Tally(long Actions, long Files, long Bytes);

    public sealed record LibraryView(long JobId, string RootPath, long Actions, long NeededBytes, long? FreeBytes, string Space);

    public sealed record UnitView(string FindingKey, string FindingKind, string Unit, long Actions, long Files, long Bytes,
        IReadOnlyDictionary<string, long> ByKind, IReadOnlyDictionary<string, long> ByState);

    public sealed record SummaryResult(
        long PlanId,
        long JobId,
        string RootPath,
        DateTime CreatedAt,
        long Actions,
        IReadOnlyDictionary<string, Tally> ByKind,
        IReadOnlyDictionary<string, long> ByState,
        long ChangedFromRecommendation,
        long WithProblems,
        long Sensitive,
        long IntoManagedArea,
        IReadOnlyList<LibraryView> Libraries,
        long Units,
        IReadOnlyList<UnitView> TopUnits,
        IReadOnlyList<string> Notes,
        HoldView? Hold = null);

    /// <summary>
    /// The hold folder of the plan (https://github.com/crack666/smart_file_organizer/issues/105): what the actions still to
    /// run would put there (every kind that takes the original away, not rejected), of that what <c>discard</c> puts there
    /// without a copy, and what lies there now. It lies on the drive of the source: only <c>sfo plan purge</c> frees room.
    /// </summary>
    public sealed record HoldView(string Folder, bool KeepSource, long Actions, long Files, long Bytes,
        long DiscardActions, long DiscardFiles, long DiscardBytes, long HeldFiles, long HeldBytes);

    public sealed record ListResult(long PlanId, long JobId, long Total, int Limit, int Offset, int? NextOffset, IReadOnlyList<ActionView> Items);

    public sealed record ChangeResult(long PlanId, IReadOnlyList<ActionView> Items);

    public sealed record RefusedView(long ActionId, IReadOnlyList<string> Problems, string Message);

    public sealed record RefusedResult(long PlanId, IReadOnlyList<RefusedView> Refused);

    public sealed record SkippedView(long ActionId, IReadOnlyList<string> Reasons);

    public sealed record DecisionResult(long PlanId, string State, IReadOnlyList<long> Changed, IReadOnlyList<SkippedView> Skipped,
        IReadOnlyDictionary<string, long> ByState, IReadOnlyList<UnreachableView> Unreachable);

    /// <summary>A root <c>sfo plan approve</c> could not read; no run starts before it is back.</summary>
    public sealed record UnreachableView(long JobId, string RootPath, string Problem);

    public sealed record AddSkippedView(string RelativePath, IReadOnlyList<string> Reasons);

    /// <summary>The answer of <c>sfo plan add</c>; <c>SkippedFiles</c> lists the first <see cref="MaxSkippedListed"/>.</summary>
    public sealed record AddResult(long PlanId, IReadOnlyDictionary<string, Tally> Added, long SkippedTotal,
        IReadOnlyDictionary<string, long> Skipped, IReadOnlyList<AddSkippedView> SkippedFiles);

    public const int DefaultTopUnits = 10;

    public const int MaxSkippedListed = 50;

    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var command = new Command("plan",
            "Plans: actions from accepted findings, to read, change and confirm; apply, undo and purge execute confirmed actions (dry run unless --execute).");
        command.Subcommands.Add(CreateCreate(host, globals));
        command.Subcommands.Add(CreateShow(host, globals));
        command.Subcommands.Add(CreateSummary(host, globals));
        command.Subcommands.Add(CreateAdd(host, globals));
        command.Subcommands.Add(CreateSet(host, globals));
        command.Subcommands.Add(CreateImport(host, globals));
        command.Subcommands.Add(CreateDecision(host, globals, "approve", approve: true,
            "Confirm actions. Only actions without problems; sensitive ones only by --action."));
        command.Subcommands.Add(CreateDecision(host, globals, "reject", approve: false, "Reject actions: they are not executed."));
        command.Subcommands.Add(CreateRun(host, globals, "apply",
            "Execute confirmed actions. Without --execute a dry run. Step 1 copies and checks; --remove-sources (step 2) moves the checked originals into the hold folder.",
            withRemove: true));
        command.Subcommands.Add(CreateRun(host, globals, "undo",
            "Take back what apply did, newest first: originals back, own copies and folders removed. Without --execute a dry run.",
            withRemove: false));
        command.Subcommands.Add(CreateRun(host, globals, "purge",
            "Remove held originals for good (empty the hold folder), only where the copy at the target still has their checksum; "
            + "discarded originals have no copy and go as they are. Cannot be undone. Without --execute a dry run.",
            withRemove: false));
        command.Subcommands.Add(CreateKeepSource(host, globals));
        return command;
    }

    // ------------------------------------------------------------------ apply, undo, purge

    private static Command CreateRun(CliHost host, GlobalOptions globals, string name, string description, bool withRemove)
    {
        var plan = PlanArgument();
        var action = new Option<long[]>("--action")
        {
            Description = "Only this action; repeatable. A sensitive action runs only when named here.",
            HelpName = "action"
        };
        var execute = new Option<bool>("--execute") { Description = "Really change files. Without it: a dry run that only reads and reports." };
        var remove = new Option<bool>("--remove-sources")
        {
            Description = "Step 2: move the originals of verified actions into the hold folder, after reading both files again."
        };
        var noNotice = new Option<bool>("--no-notice")
        {
            Description = $"With --remove-sources: leave no move notice ({SmartFileOrganizer.Domain.Models.MoveNotice.FileName}) in the folders whose originals go."
        };
        var command = new Command(name, description) { plan, action, execute };
        if (withRemove)
        {
            command.Options.Add(remove);
            command.Options.Add(noNotice);
        }

        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var services = await ctx.GetServicesAsync(ct);
            var p = ctx.ParseResult;
            var options = new PlanRunOptions((p.GetValue(action) ?? []).Distinct().ToList(), p.GetValue(execute),
                Notices: !(withRemove && p.GetValue(noNotice)));
            var executor = services.GetRequiredService<PlanExecutor>();
            var id = p.GetValue(plan);
            PlanRunReport report;
            try
            {
                report = await (name switch
                {
                    "apply" when p.GetValue(remove) => executor.RemoveSourcesAsync(id, options, ct),
                    "apply" => executor.ApplyAsync(id, options, ct),
                    "undo" => executor.UndoAsync(id, options, ct),
                    _ => executor.PurgeAsync(id, options, ct)
                });
            }
            catch (PlanException ex) when (ex is { Failure: PlanFailure.RootUnreachable, Report: not null })
            {
                // Stopped in the middle: the result says what was done before.
                return CommandOutcome.Fail(ExitCodes.Failure, ErrorCodes.RootUnreachable, ex.Message, ex.Report, () => RenderRun(ex.Report));
            }
            catch (Exception ex) when (ex is PlanException or JobReadException or FindingException or ArgumentException)
            {
                throw ToFailure(ex);
            }
            var incomplete = report.Items.Where(i => i.Outcome is "failed" or "partial" or "would_fail").ToList();
            if (report.Executed && incomplete.Count > 0)
            {
                return CommandOutcome.Fail(ExitCodes.Failure, ErrorCodes.PlanRunIncomplete,
                    $"{incomplete.Count} actions failed or were not fully done; see items.", report, () => RenderRun(report));
            }
            return CommandOutcome.Success(report, () => RenderRun(report));
        });
        return command;
    }

    private static Command CreateKeepSource(CliHost host, GlobalOptions globals)
    {
        var job = JobArguments.Create("Job id of a source (see sfo jobs).");
        var off = new Option<bool>("--off") { Description = "Allow removing originals again." };
        var command = new Command("keep-source",
            "Leave the sources of a job untouched: a move then only copies, nothing is removed. --off lifts it.")
        {
            job, off
        };
        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var services = await ctx.GetServicesAsync(ct);
            var p = ctx.ParseResult;
            var executor = services.GetRequiredService<PlanExecutor>();
            var id = p.GetValue(job);
            await Run(async () =>
            {
                await executor.SetKeepSourceAsync(id, !p.GetValue(off), ct);
                return true;
            });
            var result = new KeepSourceResult(id, await executor.GetKeepSourceAsync(id, ct));
            return CommandOutcome.Success(result, () => $"Job {result.JobId}: keep_source {(result.KeepSource ? "on" : "off")}");
        });
        return command;
    }

    public sealed record KeepSourceResult(long JobId, bool KeepSource);

    private static string RenderRun(PlanRunReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Plan {r.PlanId}, {r.Mode}{(r.Executed ? string.Empty : " (dry run: nothing changed; add --execute)")}"
                      + (r.KeepSource ? ", sources kept (keep_source)" : string.Empty));
        foreach (var i in r.Items)
        {
            sb.AppendLine($"  {i.ActionId,5} {i.Outcome,-10} {i.Kind,-13} {i.State,-9} {i.Files,5} files {ReadFormat.Size(i.Bytes),10}"
                          + (i.Reasons.Count > 0 ? $" [{string.Join(", ", i.Reasons)}]" : string.Empty));
            if (i.Detail is { } d)
                sb.AppendLine($"        {d}");
        }
        if (r.Removal.Actions > 0)
            sb.AppendLine($"  waiting for removal: {r.Removal.Actions} actions, {r.Removal.Files} files, {ReadFormat.Size(r.Removal.Bytes)} "
                          + $"(sfo plan apply {r.PlanId} --remove-sources)");
        if (r.Held is { Files: > 0 } h)
            sb.AppendLine($"  in the hold folder{(r.Executed ? string.Empty : " after this run")}: {h.Files} files, {ReadFormat.Size(h.Bytes)}"
                          + (h.DiscardedFiles > 0 ? $" ({h.DiscardedFiles} discarded, no copy exists)" : string.Empty)
                          + $"; on the drive of the source, freed only by sfo plan purge {r.PlanId}");
        foreach (var folder in r.EmptyFolders)
            sb.AppendLine($"  left empty (stays): {folder}");
        foreach (var n in r.Notices ?? [])
            sb.AppendLine($"  move notice {n.Outcome}: {n.Path} ({n.Entries} entries)" + (n.Detail is { } d ? $"; {d}" : string.Empty));
        return sb.ToString().TrimEnd();
    }

    private static Argument<long> PlanArgument() => new("plan") { Description = "Plan id (see sfo plan create).", HelpName = "plan" };

    private static Option<string> ByOption(string what) => new Option<string>("--by")
    {
        Description = $"Who {what}: human (default) or agent (a steering model).",
        HelpName = "human|agent",
        DefaultValueFactory = _ => PlanActionOrigin.Human.ToCode()
    }.WithOnly(PlanActionOrigin.Human.ToCode(), PlanActionOrigin.Agent.ToCode());

    private static Option<string> WithOnly(this Option<string> option, params string[] values)
    {
        option.AcceptOnlyFromAmong(values);
        return option;
    }

    // ------------------------------------------------------------------ create

    private static Command CreateCreate(CliHost host, GlobalOptions globals)
    {
        var job = JobArguments.Create("Job id of a source (see sfo jobs).");
        var against = new Option<long[]>("--against")
        {
            Description = "Library job whose stored comparison counts, as in sfo findings. Repeatable. Default: the libraries of the newest sfo compare.",
            HelpName = "job"
        };
        var library = new Option<long?>("--library")
        {
            Description = "Library job whose root the targets of sfo decide --targets go under. Default: the only library, when there is one.",
            HelpName = "job"
        };
        var command = new Command("create",
            "A new plan from the accepted findings of a source: one action per whole folder or per worth-keeping file. Changes no file.")
        {
            job, against, library
        };

        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var services = await ctx.GetServicesAsync(ct);
            var p = ctx.ParseResult;
            var options = new PlanCreateOptions((p.GetValue(against) ?? []).Distinct().ToList(), p.GetValue(library));
            var state = await Run(() => services.GetRequiredService<PlanService>().CreateAsync(p.GetValue(job), options, ct));
            var result = await SummaryWithHoldAsync(services, state, DefaultTopUnits, ct);
            return CommandOutcome.Success(result, () => RenderSummary(result));
        });
        return command;
    }

    // ------------------------------------------------------------------ read

    private static Command CreateShow(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var kind = new Option<string[]>("--kind")
        {
            Description = $"Only actions of this kind: {string.Join(", ", VerdictCodes.All<PlanActionKind>())}. Repeatable.",
            HelpName = "code"
        };
        kind.AcceptOnlyFromAmong([.. VerdictCodes.All<PlanActionKind>()]);
        var state = new Option<string[]>("--state")
        {
            Description = $"Only actions in this state: {string.Join(", ", VerdictCodes.All<PlanActionState>())}. Repeatable.",
            HelpName = "code"
        };
        state.AcceptOnlyFromAmong([.. VerdictCodes.All<PlanActionState>()]);
        var finding = new Option<string?>("--finding") { Description = "Only actions of this finding (key).", HelpName = "key" };
        var under = new Option<string?>("--under")
        {
            Description = "Only actions whose source lies at or below this folder (full path, or relative to the job root).",
            HelpName = "path"
        };
        var problems = new Option<bool>("--problems") { Description = "Only actions with problems." };
        var read = new ReadOptions();
        var command = new Command("show", "The actions of a plan, one page at a time, with the problems the checks find now.")
        {
            plan, kind, state, finding, under, problems
        };
        foreach (var option in read.Paging)
            command.Options.Add(option);

        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var services = await ctx.GetServicesAsync(ct);
            var p = ctx.ParseResult;
            var s = await Run(() => services.GetRequiredService<PlanService>().GetAsync(p.GetValue(plan), ct));
            var kinds = (p.GetValue(kind) ?? []).Select(k => VerdictCodes.ParseNullable<PlanActionKind>(k)!.Value).ToHashSet();
            var states = (p.GetValue(state) ?? []).Select(k => VerdictCodes.ParseNullable<PlanActionState>(k)!.Value).ToHashSet();
            var key = p.GetValue(finding);
            var dir = p.GetValue(under) is { Length: > 0 } u ? (Path.IsPathRooted(u) ? u : Path.Combine(s.Job.RootPath, u)) : null;
            var onlyProblems = p.GetValue(problems);
            var items = s.Actions
                .Where(a => kinds.Count == 0 || kinds.Contains(a.Action.Kind))
                .Where(a => states.Count == 0 || states.Contains(a.Action.State))
                .Where(a => key is null || a.Action.FindingKey == key)
                .Where(a => dir is null || PlanChecks.IsAtOrBelow(a.Action.SourcePath, dir))
                .Where(a => !onlyProblems || a.Problems.Count > 0)
                .ToList();
            var limit = p.GetValue(read.Limit);
            var offset = p.GetValue(read.Offset);
            var page = new ReadPage<PlanActionStatus>(items.Count, limit, offset, items.Skip(offset).Take(limit).ToList());
            var result = new ListResult(s.Plan.Id, s.Job.Id, page.Total, page.Limit, page.Offset, page.NextOffset,
                page.Items.Select(ActionView.From).ToList());
            return CommandOutcome.Success(result, () =>
            {
                var sb = new StringBuilder();
                foreach (var a in result.Items)
                {
                    sb.AppendLine(a.ToLine());
                    sb.AppendLine($"        {a.Reason}");
                    if (a.Note is { } note)
                        sb.AppendLine($"        note: {note}");
                }
                sb.Append(ReadFormat.PageFooter(page));
                return sb.ToString();
            });
        });
        return command;
    }

    private static Command CreateSummary(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var top = new Option<int>("--top")
        {
            Description = "How many units (findings) to list, 0 to 50.",
            DefaultValueFactory = _ => DefaultTopUnits
        };
        top.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<int>() is < 0 or > 50)
                r.AddError("--top must be between 0 and 50.");
        });
        var command = new Command("summary", "One page about a plan: counts per kind and state, room in the libraries, the largest units.")
        {
            plan, top
        };
        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var services = await ctx.GetServicesAsync(ct);
            var p = ctx.ParseResult;
            var s = await Run(() => services.GetRequiredService<PlanService>().GetAsync(p.GetValue(plan), ct));
            var result = await SummaryWithHoldAsync(services, s, p.GetValue(top), ct);
            return CommandOutcome.Success(result, () => RenderSummary(result));
        });
        return command;
    }

    // ------------------------------------------------------------------ add

    private static Command CreateAdd(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var backedUp = new Option<bool>("--backed-up")
        {
            Description = "Files a library of the plan holds with the same content: delete_source, with the place in the library."
        };
        var disposable = new Option<bool>("--disposable")
        {
            Description = "Files that are disposable, certain or likely: discard (delete_source where a library holds the content)."
        };
        var under = new Option<string?>("--under")
        {
            Description = "Only files at or below this folder (full path, or relative to the job root).",
            HelpName = "path"
        };
        var by = ByOption("adds them");
        var command = new Command("add",
            "Add files that are in no accepted finding to a plan, as proposals to confirm. Changes no file; sensitive files are never added.")
        {
            plan, backedUp, disposable, under, by
        };
        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var p = ctx.ParseResult;
            var options = new PlanAddOptions(p.GetValue(backedUp), p.GetValue(disposable), p.GetValue(under));
            if (!options.BackedUp && !options.Disposable)
                throw new CliFailureException(ExitCodes.Usage, ErrorCodes.Usage, "Name what to add: --backed-up, --disposable or both.");
            var services = await ctx.GetServicesAsync(ct);
            var origin = VerdictCodes.ParseNullable<PlanActionOrigin>(p.GetValue(by))!.Value;
            var r = await Run(() => services.GetRequiredService<PlanService>().AddAsync(p.GetValue(plan), options, origin, ct));
            var result = new AddResult(r.State.Plan.Id,
                new[] { PlanActionKind.DeleteSource, PlanActionKind.Discard }.ToDictionary(k => k.ToCode(), k =>
                {
                    var of = r.Added.Where(a => a.Kind == k).ToList();
                    return new Tally(of.Count, of.Sum(a => a.Files), of.Sum(a => a.Bytes));
                }),
                r.Skipped.Count,
                r.Skipped.SelectMany(s => s.Reasons).GroupBy(x => x, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (long)g.Count()),
                r.Skipped.Take(MaxSkippedListed).Select(s => new AddSkippedView(s.RelativePath, s.Reasons)).ToList());
            return CommandOutcome.Success(result, () =>
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Plan {result.PlanId}: {r.Added.Count} actions added, proposed; nothing on disk changed");
                foreach (var (kind, t) in result.Added.Where(k => k.Value.Actions > 0))
                    sb.AppendLine($"  {kind,-14} {t.Actions,6} actions {ReadFormat.Size(t.Bytes),10}");
                if (result.SkippedTotal > 0)
                    sb.AppendLine($"  not added: {result.SkippedTotal} files ({string.Join(", ", result.Skipped.Select(s => $"{s.Key} {s.Value}"))})");
                foreach (var s in result.SkippedFiles)
                    sb.AppendLine($"    {s.RelativePath} [{string.Join(", ", s.Reasons)}]");
                return sb.ToString().TrimEnd();
            });
        });
        return command;
    }

    // ------------------------------------------------------------------ change

    private static Command CreateSet(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var action = new Argument<long>("action") { Description = "Action id (see sfo plan show).", HelpName = "action" };
        var kind = new Option<string?>("--kind")
        {
            Description = $"New kind: {string.Join(", ", VerdictCodes.All<PlanActionKind>())}.",
            HelpName = "code"
        };
        kind.AcceptOnlyFromAmong([.. VerdictCodes.All<PlanActionKind>()]);
        var target = new Option<string?>("--target")
        {
            Description = "New target: full path of the file or folder at the target, below a library root of the plan (relative: below the only library).",
            HelpName = "path"
        };
        var clear = new Option<bool>("--clear-target") { Description = "Remove the target." };
        var reason = new Option<string?>("--reason") { Description = "Why: kept with the action.", HelpName = "text" };
        var by = ByOption("changes it");
        var command = new Command("set",
            "Change kind, target or reason of one action. Checked at once; a refused change changes nothing. The action must be confirmed again.")
        {
            plan, action, kind, target, clear, reason, by
        };
        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var services = await ctx.GetServicesAsync(ct);
            var p = ctx.ParseResult;
            var id = p.GetValue(action);
            if (p.GetValue(clear) && p.GetValue(target) is { Length: > 0 })
                throw new CliFailureException(ExitCodes.Usage, ErrorCodes.Usage, "--target and --clear-target exclude each other.");
            var change = new PlanChange(id, VerdictCodes.ParseNullable<PlanActionKind>(p.GetValue(kind)), p.GetValue(target),
                p.GetValue(clear), p.GetValue(reason));
            var origin = VerdictCodes.ParseNullable<PlanActionOrigin>(p.GetValue(by))!.Value;
            return await ChangeAsync(services, p.GetValue(plan), [change], origin, ct);
        });
        return command;
    }

    private static Command CreateImport(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var file = new Argument<string>("file")
        {
            Description = "JSON file: { \"actions\": [ { \"id\": 3, \"kind\": \"move\", \"target\": \"...\", \"reason\": \"...\" } ] }; a missing field stays, \"target\": null removes the target.",
            HelpName = "file"
        };
        var by = ByOption("changes them");
        var command = new Command("import",
            "Change many actions at once, all or none: a steering model writes its proposals here. Every change is checked as with sfo plan set.")
        {
            plan, file, by
        };
        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var p = ctx.ParseResult;
            var path = Path.GetFullPath(p.GetValue(file)!);
            if (!File.Exists(path))
                throw new CliFailureException(ExitCodes.Failure, ErrorCodes.PathNotFound, $"Import file not found: {path}");
            var changes = ParseImport(await File.ReadAllTextAsync(path, ct));
            var services = await ctx.GetServicesAsync(ct);
            var origin = VerdictCodes.ParseNullable<PlanActionOrigin>(p.GetValue(by))!.Value;
            return await ChangeAsync(services, p.GetValue(plan), changes, origin, ct);
        });
        return command;
    }

    /// <summary>Reads an import file; every problem of the file itself is a usage error of the file.</summary>
    public static IReadOnlyList<PlanChange> ParseImport(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ImportInvalid, $"Import file is not JSON: {ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("actions", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ImportInvalid, "Import file needs an object with a list \"actions\".");

            var changes = new List<PlanChange>();
            var problems = new List<string>();
            var index = 0;
            foreach (var item in list.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out var id))
                {
                    problems.Add($"entry {index}: \"id\" (number) is missing");
                    continue;
                }

                PlanActionKind? kind = null;
                if (item.TryGetProperty("kind", out var k) && k.ValueKind != JsonValueKind.Null)
                {
                    if (k.ValueKind != JsonValueKind.String || !VerdictCodes.TryParse<PlanActionKind>(k.GetString(), out var parsed))
                    {
                        problems.Add($"entry {index}: \"kind\" must be one of {string.Join(", ", VerdictCodes.All<PlanActionKind>())}");
                        continue;
                    }
                    kind = parsed;
                }

                string? target = null;
                var clear = false;
                if (item.TryGetProperty("target", out var t))
                {
                    if (t.ValueKind == JsonValueKind.Null) clear = true;
                    else if (t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } s) target = s;
                    else
                    {
                        problems.Add($"entry {index}: \"target\" must be a path or null");
                        continue;
                    }
                }

                var reason = item.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                changes.Add(new PlanChange(id, kind, target, clear, reason));
            }

            if (problems.Count > 0)
                throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ImportInvalid, "Import file: " + string.Join("; ", problems));
            return changes;
        }
    }

    private static async Task<CommandOutcome> ChangeAsync(
        IServiceProvider services, long planId, IReadOnlyList<PlanChange> changes, PlanActionOrigin origin, CancellationToken ct)
    {
        try
        {
            var state = await services.GetRequiredService<PlanService>().ChangeAsync(planId, changes, origin, ct);
            var ids = changes.Select(c => c.ActionId).ToHashSet();
            var result = new ChangeResult(state.Plan.Id, state.Actions.Where(a => ids.Contains(a.Action.Id)).Select(ActionView.From).ToList());
            return CommandOutcome.Success(result, () => string.Join(Environment.NewLine, result.Items.Select(a => a.ToLine())));
        }
        catch (PlanException ex) when (ex.Failure == PlanFailure.ChangeRefused)
        {
            var result = new RefusedResult(planId, ex.Refused.Select(r => new RefusedView(r.ActionId, r.Problems.Select(p => p.ToCode()).ToList(), r.Message)).ToList());
            return CommandOutcome.Fail(ExitCodes.Failure, ErrorCodes.PlanChangeRefused, ex.Message, result,
                () => string.Join(Environment.NewLine, result.Refused.Select(r => "refused: " + r.Message)));
        }
        catch (Exception ex) when (ex is PlanException or JobReadException or ArgumentException)
        {
            throw ToFailure(ex);
        }
    }

    // ------------------------------------------------------------------ approve, reject

    private static Command CreateDecision(CliHost host, GlobalOptions globals, string name, bool approve, string description)
    {
        var plan = PlanArgument();
        var action = new Option<long[]>("--action") { Description = "Action id. Repeatable.", HelpName = "action" };
        var dir = new Option<string?>("--dir")
        {
            Description = "Every action whose source lies at or below this folder (full path, or relative to the job root).",
            HelpName = "path"
        };
        var all = new Option<bool>("--all") { Description = "Every action of the plan." };
        var by = ByOption(approve ? "confirms" : "rejects");
        var command = new Command(name, description) { plan, action, dir, all, by };
        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var p = ctx.ParseResult;
            var ids = (p.GetValue(action) ?? []).Distinct().ToList();
            var selection = new PlanSelection(ids, p.GetValue(dir), p.GetValue(all));
            if (ids.Count == 0 && selection.Dir is null && !selection.All)
                throw new CliFailureException(ExitCodes.Usage, ErrorCodes.Usage, "Name the actions: --action, --dir or --all.");
            var services = await ctx.GetServicesAsync(ct);
            var origin = VerdictCodes.ParseNullable<PlanActionOrigin>(p.GetValue(by))!.Value;
            var r = await Run(() => services.GetRequiredService<PlanService>().DecideAsync(p.GetValue(plan), selection, approve, origin, ct));
            var result = new DecisionResult(r.State.Plan.Id,
                (approve ? PlanActionState.Approved : PlanActionState.Rejected).ToCode(),
                r.Changed,
                r.Skipped.Select(s => new SkippedView(s.ActionId, s.Reasons)).ToList(),
                ByState(r.State),
                (r.Unreachable ?? []).Select(u => new UnreachableView(u.Job.Id, u.Job.RootPath, u.Problem)).ToList());
            return CommandOutcome.Success(result, () =>
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Plan {result.PlanId}: {result.Changed.Count} actions {result.State}, {result.Skipped.Count} skipped");
                foreach (var s in result.Skipped)
                    sb.AppendLine($"  skipped {s.ActionId}: {string.Join(", ", s.Reasons)}");
                if (r.Unreachable is { Count: > 0 } away)
                    sb.AppendLine($"  warning: cannot read {PlanService.Describe(away)}. The targets there were not checked, and nothing runs until it is connected.");
                return sb.ToString().TrimEnd();
            });
        });
        return command;
    }

    // ------------------------------------------------------------------ summary

    /// <summary>The summary with its hold folder: what goes there, what lies there and what the purge frees.</summary>
    private static async Task<SummaryResult> SummaryWithHoldAsync(IServiceProvider services, PlanState s, int top, CancellationToken ct)
    {
        var executor = services.GetRequiredService<PlanExecutor>();
        var held = await executor.GetHeldAsync(s.Plan.Id, ct);
        var keep = await executor.GetKeepSourceAsync(s.Job.Id, ct);
        return Summary(s, services.GetService<IFreeSpaceProbe>(), top) with { Hold = Hold(s, held, keep) };
    }

    public static HoldView Hold(PlanState s, PlanHoldSummary held, bool keepSource)
    {
        var going = s.Actions.Select(a => a.Action)
            .Where(a => PlanChecks.RemovesSource(a.Kind) && a.State is PlanActionState.Proposed or PlanActionState.Approved or PlanActionState.Verified)
            .ToList();
        var discard = going.Where(a => a.Kind == PlanActionKind.Discard).ToList();
        return new HoldView(held.Folder, keepSource, going.Count, going.Sum(a => a.Files), going.Sum(a => a.Bytes),
            discard.Count, discard.Sum(a => a.Files), discard.Sum(a => a.Bytes), held.Files, held.Bytes);
    }

    public static SummaryResult Summary(PlanState s, IFreeSpaceProbe? probe, int top)
    {
        var actions = s.Actions;
        var byKind = Enum.GetValues<PlanActionKind>().ToDictionary(k => k.ToCode(), k =>
        {
            var of = actions.Where(a => a.Action.Kind == k).ToList();
            return new Tally(of.Count, of.Sum(a => a.Action.Files), of.Sum(a => a.Action.Bytes));
        });
        var libraries = s.Libraries.Select(l =>
        {
            var into = actions.Where(a => a.Action.LibraryJobId == l.Id && PlanChecks.Writes(a.Action.Kind)
                                          && a.Action.State is not PlanActionState.Rejected).ToList();
            // What is copied already takes its room in the free space; it is not needed a second time.
            var needed = into.Where(a => a.Action.State is not (PlanActionState.Verified or PlanActionState.Executed)).Sum(a => a.Action.Bytes);
            var free = probe?.AvailableBytes(l.RootPath);
            var space = free is null ? TargetSpace.Unknown : free >= needed ? TargetSpace.Enough : TargetSpace.NotEnough;
            return new LibraryView(l.Id, l.RootPath, into.Count, needed, free, space.ToCode());
        }).ToList();
        var units = actions.GroupBy(a => a.Action.FindingKey, StringComparer.Ordinal)
            .Select(g => new UnitView(g.Key, g.First().Action.FindingKindCode, g.First().Action.Unit, g.Count(),
                g.Sum(a => a.Action.Files), g.Sum(a => a.Action.Bytes),
                g.GroupBy(a => a.Action.Kind.ToCode()).ToDictionary(x => x.Key, x => (long)x.Count()),
                g.GroupBy(a => a.Action.State.ToCode()).ToDictionary(x => x.Key, x => (long)x.Count())))
            .OrderByDescending(u => u.Bytes).ThenBy(u => u.FindingKey, StringComparer.Ordinal)
            .ToList();
        return new SummaryResult(
            s.Plan.Id, s.Job.Id, s.Job.RootPath, s.Plan.CreatedAt, actions.Count, byKind, ByState(s),
            actions.Count(a => a.Action.Kind != a.Action.Recommended),
            actions.Count(a => a.Problems.Count > 0),
            actions.Count(a => a.Action.Sensitive),
            actions.Count(a => a.IntoManagedArea),
            libraries, units.Count, units.Take(Math.Max(0, top)).ToList(), s.Plan.Notes);
    }

    private static IReadOnlyDictionary<string, long> ByState(PlanState s) =>
        Enum.GetValues<PlanActionState>().ToDictionary(k => k.ToCode(), k => (long)s.Actions.Count(a => a.Action.State == k));

    private static string RenderSummary(SummaryResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Plan {r.PlanId} for job {r.JobId} ({r.RootPath}): {r.Actions} actions in {r.Units} units");
        foreach (var (kind, t) in r.ByKind.Where(k => k.Value.Actions > 0))
            sb.AppendLine($"  {kind,-14} {t.Actions,6} actions {t.Files,7} files {ReadFormat.Size(t.Bytes),10}");
        sb.AppendLine("  states: " + string.Join(", ", r.ByState.Where(s => s.Value > 0).Select(s => $"{s.Key} {s.Value}")));
        if (r.WithProblems > 0) sb.AppendLine($"  with problems: {r.WithProblems} (sfo plan show {r.PlanId} --problems)");
        if (r.Sensitive > 0) sb.AppendLine($"  sensitive, decided one by one: {r.Sensitive}");
        if (r.IntoManagedArea > 0) sb.AppendLine($"  into a managed area (its program must read it in again): {r.IntoManagedArea}");
        foreach (var l in r.Libraries)
            sb.AppendLine($"  library job {l.JobId} {l.RootPath}: {ReadFormat.Size(l.NeededBytes)} needed, "
                          + $"{(l.FreeBytes is { } free ? ReadFormat.Size(free) : "unknown")} free ({l.Space})");
        if (r.Hold is { } h && (h.Actions > 0 || h.HeldFiles > 0))
        {
            sb.AppendLine($"  hold folder {h.Folder}: {h.Actions} actions, {h.Files} files, {ReadFormat.Size(h.Bytes)} still to go there"
                          + (h.DiscardActions > 0 ? $" ({h.DiscardActions} discard, {ReadFormat.Size(h.DiscardBytes)}, without a copy)" : string.Empty)
                          + (h.KeepSource ? "; keep_source is on, nothing is removed" : string.Empty));
            sb.AppendLine($"    held now: {h.HeldFiles} files, {ReadFormat.Size(h.HeldBytes)}. The hold folder lies on the drive of the source: "
                          + $"room there is freed only by sfo plan purge {r.PlanId}.");
        }
        foreach (var u in r.TopUnits)
            sb.AppendLine($"  {u.FindingKey,-24} {u.Actions,5} actions {ReadFormat.Size(u.Bytes),10}  {u.Unit}");
        foreach (var note in r.Notes)
            sb.AppendLine("  note: " + note);
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------ errors

    private static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is PlanException or JobReadException or FindingException or ArgumentException)
        {
            throw ToFailure(ex);
        }
    }

    private static CliFailureException ToFailure(Exception ex) => ex switch
    {
        JobReadException j => ReadFormat.ToFailure(j),
        FindingException { Failure: FindingFailure.WrongRole } => new CliFailureException(ExitCodes.Failure, ErrorCodes.WrongRole, ex.Message),
        FindingException { Failure: FindingFailure.ComparisonNotFound } => new CliFailureException(ExitCodes.Failure, ErrorCodes.ComparisonNotFound, ex.Message),
        PlanException p => p.Failure switch
        {
            PlanFailure.NotFound => new CliFailureException(ExitCodes.Failure, ErrorCodes.PlanNotFound, ex.Message),
            PlanFailure.ActionNotFound => new CliFailureException(ExitCodes.Failure, ErrorCodes.ActionNotFound, ex.Message),
            PlanFailure.WrongRole => new CliFailureException(ExitCodes.Failure, ErrorCodes.WrongRole, ex.Message),
            PlanFailure.RootUnreachable => new CliFailureException(ExitCodes.Failure, ErrorCodes.RootUnreachable, ex.Message),
            PlanFailure.RunActive => new CliFailureException(ExitCodes.Failure, ErrorCodes.PlanRunActive, ex.Message),
            PlanFailure.LibraryInvalid => new CliFailureException(ExitCodes.Failure, ErrorCodes.LibraryInvalid, ex.Message),
            _ => new CliFailureException(ExitCodes.Failure, ErrorCodes.PlanChangeRefused, ex.Message)
        },
        ArgumentException => new CliFailureException(ExitCodes.Failure, ErrorCodes.SettingsInvalid, ex.Message),
        _ => new CliFailureException(ExitCodes.Failure, ErrorCodes.InternalError, ex.Message)
    };
}
