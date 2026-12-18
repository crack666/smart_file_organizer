using System.CommandLine;
using System.Text;
using System.Text.Json;
using SmartFileOrganizer.Application.Discovery;
using SmartFileOrganizer.Cli.Contract;

namespace SmartFileOrganizer.Cli.Commands;

/// <summary>
/// <c>sfo discover &lt;folders.json&gt; [--files &lt;files.json&gt;]</c>: which folders of a large target are worth a full
/// <c>sfo scan</c>, from a metadata inventory of the Speicherfresser command line
/// (https://github.com/crack666/smart_file_organizer/issues/130, docs/discovery.md). Reads only the two reports:
/// no database, no file of the target, no model; it changes nothing.
/// </summary>
public static class DiscoverCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var folders = new Argument<string>("folders-json")
        {
            Description = "The output of 'speicherfresser folders <target> --top <n> --json'."
        };
        var files = new Option<string?>("--files")
        {
            Description = "The output of 'speicherfresser files <target> --top <n> --json' for the same target. Without it only names and bytes decide."
        };
        var slots = new Option<int>("--slots")
        {
            Description = "How many folders to propose at most (default 20); half of them are kept for folders with documents or photos.",
            DefaultValueFactory = _ => 20
        };
        var top = new Option<int?>("--top")
        {
            Description = "The --top given to the scanner, so a folder list of exactly that length is reported as possibly cut."
        };

        var command = new Command("discover",
            "Propose folders of a large target for a full scan, from a Speicherfresser metadata inventory; documents and photos " +
            "get their own share of the slots, caches and builds are left to the technical clean-up. Reads only the reports.")
        {
            folders, files, slots, top
        };

        CommandRunner.SetHandler(command, host, globals, (ctx, _) =>
        {
            var inventory = Read(ctx.ParseResult.GetValue(folders)!, ctx.ParseResult.GetValue(files), ctx.ParseResult.GetValue(top));
            var count = ctx.ParseResult.GetValue(slots);
            if (count < 1)
                throw new CliFailureException(ExitCodes.Usage, ErrorCodes.Usage, "--slots must be at least 1.");
            var result = DiscoveryPreselector.Select(inventory, new DiscoveryOptions { Slots = count });
            return Task.FromResult(CommandOutcome.Success(result, () => Render(result)));
        });
        return command;
    }

    private static DiscoveryInventory Read(string foldersPath, string? filesPath, int? top)
    {
        string Load(string path)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
                throw new CliFailureException(ExitCodes.Failure, ErrorCodes.PathNotFound, $"File '{full}' does not exist.");
            return File.ReadAllText(full, Encoding.UTF8);
        }

        var foldersJson = Load(foldersPath);
        var filesJson = filesPath is null ? null : Load(filesPath);
        try
        {
            return SpeicherfresserReports.Read(foldersJson, filesJson, top);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            throw new CliFailureException(ExitCodes.Failure, ErrorCodes.InventoryInvalid, $"Not a usable Speicherfresser report: {ex.Message}");
        }
    }

    private static string Render(DiscoveryResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{r.Candidates.Count} folder(s) proposed for a full scan: {r.FilesSelected} of {r.FilesTotal} file(s).");
        foreach (var c in r.Candidates)
        {
            sb.AppendLine($"  [{c.Lane}] {c.Path}  ({c.Files} file(s))");
            foreach (var reason in c.Reasons)
                sb.AppendLine($"      {reason}");
        }
        if (r.Technical.Count > 0)
        {
            sb.AppendLine($"{r.Technical.Count} technical folder(s), left to the technical clean-up:");
            foreach (var t in r.Technical.Take(10))
                sb.AppendLine($"  {t.Path}  ({t.Files} file(s))");
            if (r.Technical.Count > 10)
                sb.AppendLine($"  ... and {r.Technical.Count - 10} more");
        }
        foreach (var gap in r.Gaps)
            sb.AppendLine($"gap: {gap}");
        return sb.ToString().TrimEnd();
    }
}
