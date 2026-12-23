using System.CommandLine;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Cli.Contract;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Infrastructure.Ollama;

namespace SmartFileOrganizer.Cli.Commands;

/// <summary><c>sfo analyze &lt;job&gt;</c>: runs the AI phases for a scanned job and waits for them.</summary>
public static class AnalyzeCommand
{
    public sealed record PhaseRunView(AiPhases Phase, long Total, long Processed, int Errors, string Message, int Retried, int SecondChecks,
        int Reused = 0);

    /// <summary>Set when the run ended because the model server stayed away (exit code 4).</summary>
    public sealed record ModelServerLostView(string Phase, DateTime Since, string Cause, double WaitedSeconds);

    /// <summary>What <c>--against</c> left out: files and folders the library holds by content (<c>backed_up</c>).</summary>
    /// <param name="Against">The first library job named; <paramref name="Libraries"/> lists all of them.</param>
    public sealed record BackedUpView(long Against, long ComparisonId, int Files, int Directories, IReadOnlyList<long> Libraries);

    /// <param name="ModelCalls">Calls and tokens of this run per call kind, as the model server counted them.</param>
    /// <param name="BackedUp">Set with <c>--against</c>; null without.</param>
    public sealed record AnalyzeResult(long JobId, string Model, int Parallel, IReadOnlyList<PhaseRunView> Phases, int ErrorCount,
        ModelServerLostView? ModelServerLost = null, IReadOnlyList<ModelCallUsage>? ModelCalls = null, BackedUpView? BackedUp = null);

    /// <summary>Accepted values of <c>--phase</c>.</summary>
    public static readonly IReadOnlyDictionary<string, AiPhases> PhaseNames = new Dictionary<string, AiPhases>
    {
        ["pre_assessment"] = AiPhases.PreAssessment,
        ["classification"] = AiPhases.Classification,
        ["summary"] = AiPhases.Summary,
        ["all"] = AiPhases.All
    };

    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var job = JobArguments.Create("Job id of a completed scan (see sfo jobs).");
        var phase = new Option<string[]>("--phase")
        {
            Description = "Phase(s) to run: pre_assessment, classification, summary or all (default). Repeatable.",
            HelpName = "phase",
            AllowMultipleArgumentsPerToken = true
        };
        phase.AcceptOnlyFromAmong([.. PhaseNames.Keys]);
        var parallel = new Option<int?>("--parallel")
        {
            Description = "Concurrent model requests for this run (1-8). Default: Model.Parallel, else Ollama.MaxParallelRequests from settings.",
            HelpName = "n"
        };
        parallel.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<int?>() is { } n && (n < 1 || n > 8))
                r.AddError("--parallel must be between 1 and 8.");
        });
        var model = new Option<string?>("--model")
        {
            Description = "Model for this run. Default: the model in settings. Not saved.",
            HelpName = "name"
        };

        var retryErrors = new Option<bool>("--retry-errors")
        {
            Description = "Try files that failed in an earlier run again (classification phase). Files with a result are not called again."
        };

        var against = new Option<long[]>("--against")
        {
            Description = "Library job whose stored comparison (sfo compare) applies: files backed_up there are not judged, " +
                          "folders fully backed_up get no pre-assessment and no summary. Repeatable: backed_up in any of them counts. " +
                          "Without it the whole job is analysed.",
            HelpName = "job"
        };

        var command = new Command("analyze", "Run the AI phases (directory pre-assessment, file classification, directory summaries) for a job.")
        {
            job, phase, parallel, model, retryErrors, against
        };

        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var services = await ctx.GetServicesAsync(ct);
            var jobId = ctx.ParseResult.GetValue(job);
            var scanJob = await JobArguments.RequireJobAsync(services.GetRequiredService<ScanJobService>(), jobId, ct);
            if (scanJob.Role == ScanRole.Library)
            {
                throw new CliFailureException(ExitCodes.Failure, ErrorCodes.WrongRole,
                    $"Job {jobId} is a library (the organised archive); it is only read and compared, never analysed by a model.");
            }
            if (scanJob.Status != JobStatus.Completed)
            {
                throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ScanNotCompleted,
                    $"Job {jobId} is {scanJob.Status.ToString().ToLowerInvariant()}; finish the scan first (sfo scan --resume {jobId}).");
            }

            var againstJobIds = (ctx.ParseResult.GetValue(against) ?? []).Distinct().ToList();
            foreach (var lib in againstJobIds)
            {
                if (await services.GetRequiredService<BackedUpSkipService>().FindComparisonAsync(jobId, lib, ct) is null)
                {
                    throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ComparisonNotFound,
                        $"No comparison of job {jobId} against library job {lib} is stored; run first: sfo compare {jobId} {string.Join(" ", againstJobIds.Select(l => $"--against {l}"))}");
                }
            }

            // Per-run overrides; OllamaSettingsService is not called, so settings.json stays untouched.
            var ollama = services.GetRequiredService<OllamaOptions>();
            if (ctx.ParseResult.GetValue(model) is { Length: > 0 } m)
                ollama.Model = m;
            if (ctx.ParseResult.GetValue(parallel) is { } n)
                ollama.MaxParallelRequests = n;

            var phases = ParsePhases(ctx.ParseResult.GetValue(phase));
            var meter = services.GetRequiredService<ModelUsageMeter>();
            var slots = Math.Clamp(ollama.MaxParallelRequests, 1, 8);
            ctx.Progress.RemainingByCalls = (name, done, open) => RemainingByCalls(meter.Snapshot(), name, done, open, slots);
            var progress = new SynchronousProgress<AiPhaseProgress>(p => ctx.Progress.Report(
                PhaseName(p.Phase), p.Progress.ProcessedFiles, p.Progress.TotalFiles, p.Progress.ErrorCount,
                p.Progress.CurrentPath, p.Progress.StatusText));

            AiPipelineRunResult run;
            try
            {
                run = await services.GetRequiredService<AiClassificationCoordinator>().RunAsync(
                    jobId, phases, progress, ct, ctx.ParseResult.GetValue(retryErrors),
                    (p, wait) => ctx.Progress.ReportWait(PhaseName(p), wait.State.ToCode(), wait.Since, wait.Cause.ToCode(),
                        wait.Waited, WaitText(wait)),
                    againstJobIds);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return CommandOutcome.Cancelled($"Analysis interrupted. Results so far are saved; resume with: sfo analyze {jobId}");
            }

            if (!run.OllamaAvailable)
            {
                return CommandOutcome.Fail(ExitCodes.OllamaUnavailable, ErrorCodes.OllamaUnavailable,
                    $"The model server is not reachable at {ollama.BaseUrl}. Check with: sfo doctor");
            }

            var result = new AnalyzeResult(
                jobId,
                ollama.Model,
                Math.Clamp(ollama.MaxParallelRequests, 1, 8),
                run.Phases.Select(p => new PhaseRunView(p.Phase, p.Result.TotalFiles, p.Result.ProcessedFiles, p.Result.ErrorCount, p.Result.StatusText,
                    p.Result.RetriedFiles, p.Result.SecondChecks, p.Result.Reused)).ToList(),
                run.ErrorCount,
                run.Lost is { } l ? new ModelServerLostView(PhaseName(l.Phase), l.Since, l.Cause.ToCode(), Math.Round(l.Waited.TotalSeconds, 1)) : null,
                services.GetRequiredService<ModelUsageMeter>().Snapshot(),
                run.BackedUp is { } b ? new BackedUpView(b.AgainstJobId, b.ComparisonId, b.Files, b.Directories, b.Libraries) : null);

            if (run.Lost is { } lost)
            {
                return CommandOutcome.Fail(ExitCodes.ModelServerLost, ErrorCodes.ModelServerLost,
                    $"The model server at {ollama.BaseUrl} did not answer for {lost.Waited.TotalMinutes:F1} min " +
                    $"(since {lost.Since:yyyy-MM-dd HH:mm:ss}Z, {lost.Cause.ToCode()}), during {PhaseName(lost.Phase)}. " +
                    $"Files and folders not judged stay open; continue with: sfo analyze {jobId}",
                    result, () => Render(result));
            }
            return CommandOutcome.Success(result, () => Render(result));
        });

        return command;
    }

    /// <summary>
    /// Seconds left in a phase from the model calls of this run (https://github.com/crack666/smart_file_organizer/issues/71):
    /// the server time its calls took per item done so far (a second check counts with its file, an item decided by rule
    /// adds none), times the open items, spread over the parallel calls. Null before the first call of the phase, for a
    /// phase without model calls, and when the server reports no times. Leaves out reading the files and waiting for the
    /// server; the rate in the same line covers those once it has its first seconds.
    /// </summary>
    public static long? RemainingByCalls(IReadOnlyList<ModelCallUsage> calls, string phase, long done, long open, int parallel)
    {
        string[] kinds = phase switch
        {
            "pre_assessment" => [ModelCallKinds.PreAssessment],
            "classification" => [ModelCallKinds.Classification, ModelCallKinds.SecondCheck],
            "summary" => [ModelCallKinds.Summary],
            _ => []
        };
        if (done <= 0 || open <= 0 || kinds.Length == 0)
            return null;
        var seconds = calls.Where(c => kinds.Contains(c.Kind, StringComparer.Ordinal)).Sum(c => c.Calls * c.MeanSeconds);
        if (seconds <= 0)
            return null;
        return (long)Math.Ceiling(seconds / done * open / Math.Max(1, parallel));
    }

    public static AiPhases ParsePhases(string[]? names)
    {
        if (names == null || names.Length == 0)
            return AiPhases.All;
        return names.Aggregate(AiPhases.None, (acc, name) => acc | PhaseNames[name]);
    }

    public static string PhaseName(AiPhases phase) => phase switch
    {
        AiPhases.PreAssessment => "pre_assessment",
        AiPhases.Classification => "classification",
        AiPhases.Summary => "summary",
        _ => "analyze"
    };

    private static string Render(AnalyzeResult r)
    {
        var sb = new StringBuilder($"Job {r.JobId}, model {r.Model}, parallel {r.Parallel}");
        if (r.BackedUp is { } b)
            sb.Append($"{Environment.NewLine}  already in library job{(b.Libraries.Count > 1 ? "s" : "")} {string.Join(", ", b.Libraries)}: {b.Files} files and {b.Directories} folders left out");
        foreach (var p in r.Phases)
            sb.Append($"{Environment.NewLine}  {PhaseName(p.Phase),-15} {p.Processed}/{p.Total}, {p.Errors} errors  {p.Message}");
        if (r.ModelServerLost is { } lost)
            sb.Append($"{Environment.NewLine}  {lost.Phase,-15} stopped: the model server did not answer for {lost.WaitedSeconds:F0}s");
        if (r.ModelCalls is { Count: > 0 } calls)
            AppendModelCalls(sb.AppendLine().AppendLine("Model calls:"), calls);
        return sb.ToString().TrimEnd();
    }

    /// <summary>One line per call kind: calls, prompt tokens and the share from the server cache, answer tokens, mean time.</summary>
    public static StringBuilder AppendModelCalls(StringBuilder sb, IReadOnlyList<ModelCallUsage> calls)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var c in calls)
        {
            var cached = c.PromptTokens > 0 ? (double)c.CachedPromptTokens / c.PromptTokens : 0;
            sb.AppendLine(inv, $"  {c.Kind,-15} {c.Calls} calls, prompt {c.PromptTokens} tokens ({cached:P0} cached), answer {c.AnswerTokens} tokens, {c.MeanSeconds:F2}s per call{(c.CutOff > 0 ? $", {c.CutOff} cut off" : "")}");
        }
        return sb;
    }

    /// <summary>The line people read on stderr when the run starts or stops waiting.</summary>
    public static string WaitText(ModelServerWaitEvent wait) => wait.State switch
    {
        ModelServerWaitState.Waiting =>
            $"waiting for the model server since {wait.Since:yyyy-MM-dd HH:mm:ss}Z ({wait.Cause.ToCode()}); held calls continue when it answers",
        ModelServerWaitState.Resumed =>
            $"model server answers again after {wait.Waited.TotalSeconds:F0}s; continuing",
        _ => $"model server did not answer for {wait.Waited.TotalMinutes:F1} min; stopping, open items stay open"
    };
}
