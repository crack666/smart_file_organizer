using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SmartFileOrganizer.Application.Exchange;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Cli.Contract;
using SmartFileOrganizer.Domain.Interfaces;

namespace SmartFileOrganizer.Cli.Commands;

/// <summary>
/// <c>sfo export &lt;job&gt; --csv &lt;file&gt;</c>: every file of a job as CSV; <c>sfo export &lt;job&gt; --format jsonl
/// --out &lt;folder&gt;</c>: the job in the open exchange format (docs/data-format.md). Both through the output guard.
/// </summary>
public static class ExportCommand
{
    public const string Csv = "csv";
    public const string Jsonl = "jsonl";

    public sealed record ExportResult(long JobId, string Path, int Rows, bool IncludeSensitive);

    /// <summary>Result of <c>--format jsonl</c>: the folder, the files written and the lines in each.</summary>
    public sealed record ExchangeExportResult(long JobId, string Format, string FormatVersion, string Path,
        IReadOnlyList<string> Files, int Directories, int FileLines, bool IncludeSensitive, int? Findings = null, int? PlanActions = null);

    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var job = JobArguments.Create("Job id (see sfo jobs).");
        var csv = new Option<string>("--csv")
        {
            Description = "Target file of the CSV export (UTF-8 with BOM). An earlier export is replaced, no other file.",
            HelpName = "file"
        };
        var format = new Option<string>("--format")
        {
            Description = "csv (default, needs --csv) or jsonl: job.json, directories.jsonl and files.jsonl in --out (docs/data-format.md).",
            HelpName = "format"
        };
        format.AcceptOnlyFromAmong(Csv, Jsonl);
        var outFolder = new Option<string>("--out")
        {
            Description = "Folder of the jsonl export; created when its parent exists. Files of an earlier export are replaced, no others.",
            HelpName = "folder"
        };
        var read = new ReadOptions();

        var command = new Command("export", "Write a job to a CSV file or, with --format jsonl, to the open exchange format. Writes nothing else.")
        {
            job, csv, format, outFolder, read.IncludeSensitive
        };

        CommandRunner.SetHandler(command, host, globals, async (ctx, ct) =>
        {
            var chosen = ctx.ParseResult.GetValue(format) ?? (ctx.ParseResult.GetValue(outFolder) is not null ? Jsonl : Csv);
            var csvPath = ctx.ParseResult.GetValue(csv);
            var outPath = ctx.ParseResult.GetValue(outFolder);
            if (chosen == Csv && (csvPath is null || outPath is not null))
                throw new CliFailureException(ExitCodes.Usage, ErrorCodes.Usage, "The CSV export needs --csv <file> and no --out.");
            if (chosen == Jsonl && (outPath is null || csvPath is not null))
                throw new CliFailureException(ExitCodes.Usage, ErrorCodes.Usage, "--format jsonl needs --out <folder> and no --csv.");

            var services = await ctx.GetServicesAsync(ct);
            var jobId = ctx.ParseResult.GetValue(job);

            // Read the job through the repository: ScanJobService.GetJobAsync may store a normalised status.
            if (await services.GetRequiredService<IScanJobRepository>().GetByIdAsync(jobId, ct) is null)
                throw new CliFailureException(ExitCodes.Failure, ErrorCodes.JobNotFound, $"Job {jobId} not found.");

            var output = read.GetOutput(ctx);
            return chosen == Jsonl
                ? await ExportJsonlAsync(services, jobId, outPath!, output, ct)
                : await ExportCsvAsync(services, jobId, csvPath!, output, ct);
        });

        return command;
    }

    private static async Task<CommandOutcome> ExportCsvAsync(IServiceProvider services, long jobId, string path,
        Application.Sensitivity.SensitiveOutputOptions output, CancellationToken ct)
    {
        var target = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(target);
        if (folder is null || !Directory.Exists(folder))
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.PathNotFound, $"Folder of '{target}' does not exist.");
        RequireOwn(target, line => line.TrimStart('\uFEFF').StartsWith(string.Join(',', ScanExportService.Columns.Take(4)), StringComparison.Ordinal));

        int rows;
        try
        {
            rows = await services.GetRequiredService<ScanExportService>().ExportJobToFileAsync(jobId, target, output, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ExportFailed, ex.Message);
        }

        var result = new ExportResult(jobId, target, rows, output.IncludeSensitive);
        return CommandOutcome.Success(result, () => $"{rows} rows written to {target}");
    }

    private static async Task<CommandOutcome> ExportJsonlAsync(IServiceProvider services, long jobId, string path,
        Application.Sensitivity.SensitiveOutputOptions output, CancellationToken ct)
    {
        var target = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(target);
        if (!Directory.Exists(target) && (parent is null || !Directory.Exists(parent)))
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.PathNotFound, $"Neither '{target}' nor its parent folder exists.");

        // All of them before the first is written, so a refused export leaves the folder as it was.
        RequireOwn(Path.Combine(target, ExchangeFormat.JobFile), null);
        RequireOwn(Path.Combine(target, ExchangeFormat.DirectoriesFile), line => HasFields(line, "id", "relative_path", "depth"));
        RequireOwn(Path.Combine(target, ExchangeFormat.FilesFile), line => HasFields(line, "id", "relative_path", "size_bytes"));
        RequireOwn(Path.Combine(target, ExchangeFormat.FindingsFile), line => HasFields(line, "key", "rank", "kind"));
        RequireOwn(Path.Combine(target, ExchangeFormat.PlanFile), line => HasFields(line, "id", "plan_id", "kind"));

        ExchangeExportService.ExportSummary summary;
        try
        {
            Directory.CreateDirectory(target);
            summary = await services.GetRequiredService<ExchangeExportService>().ExportAsync(jobId, target, output, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ExportFailed, ex.Message);
        }
        catch (JobReadException ex)
        {
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.JobNotFound, ex.Message);
        }

        var result = new ExchangeExportResult(jobId, ExchangeFormat.Name, ExchangeFormat.Version, target, summary.Written,
            summary.Directories, summary.Files, output.IncludeSensitive, summary.Findings, summary.PlanActions);
        return CommandOutcome.Success(result,
            () => $"{summary.Directories} directories and {summary.Files} files"
                + (summary.Findings is { } findings ? $", {findings} findings and {summary.PlanActions} plan actions" : string.Empty)
                + $" written to {target} ({ExchangeFormat.Name} {ExchangeFormat.Version})");
    }

    /// <summary>
    /// An export replaces only what an earlier export wrote (or an empty file). Any other file of that name belongs to the
    /// person and stays (since 31.12.2026; until then it was overwritten).
    /// </summary>
    /// <param name="isOwn">Whether the first line is one of an export; null for <c>job.json</c>, which names its format.</param>
    private static void RequireOwn(string path, Func<string, bool>? isOwn)
    {
        if (!File.Exists(path)) return;
        bool own;
        try
        {
            if (isOwn is not null)
                own = File.ReadLines(path).FirstOrDefault() is not { } first || isOwn(first);
            else
            {
                using var stream = File.OpenRead(path);
                own = stream.Length == 0;
                if (!own)
                {
                    using var doc = JsonDocument.Parse(stream);
                    own = doc.RootElement.ValueKind == JsonValueKind.Object
                          && doc.RootElement.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String
                          && format.GetString() == ExchangeFormat.Name;
                }
            }
        }
        catch (JsonException)
        {
            own = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.ExportFailed, ex.Message);
        }
        if (!own)
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.OutputExists,
                $"'{path}' exists and is no earlier export of sfo; it is not replaced. Name another place, or remove it yourself.");
    }

    private static bool HasFields(string line, params string[] names)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object && names.All(n => doc.RootElement.TryGetProperty(n, out _));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
