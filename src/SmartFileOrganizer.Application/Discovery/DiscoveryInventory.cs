using System.Globalization;
using System.Text.Json;

namespace SmartFileOrganizer.Application.Discovery;

/// <summary>One folder of a metadata inventory: sizes and counts include everything below it.</summary>
public sealed record InventoryFolder(string Path, long Allocated, long Size, long Files, long Folders, DateTimeOffset? Modified);

/// <summary>One file of a metadata inventory. <paramref name="Links"/> is the number of names of a hard-linked file.</summary>
public sealed record InventoryFile(string Path, long Allocated, long Size, DateTimeOffset? Modified, int Links = 1);

/// <summary>How the inventory was taken, as the producing tool reports it.</summary>
/// <param name="Source">The scanner's way (<c>mft</c>, <c>task</c>, <c>dir</c>, ...).</param>
/// <param name="Unreadable">Folders the scanner could not list; their content is unknown, not empty.</param>
/// <param name="FolderLimit">True when the folder list may be cut (a <c>--top</c> limit was reached).</param>
public sealed record InventoryScan(string Source, string Target, DateTimeOffset? TakenUtc, long SkippedEntries,
    IReadOnlyList<string> Unreadable, IReadOnlyList<string> Notes, bool FolderLimit, bool FileLimit);

/// <summary>
/// A metadata inventory of one target: names, sizes, counts and times, never file content
/// (https://github.com/crack666/smart_file_organizer/issues/130).
/// </summary>
public sealed record DiscoveryInventory(InventoryScan Scan, IReadOnlyList<InventoryFolder> Folders, IReadOnlyList<InventoryFile>? Files);

/// <summary>
/// Reads the JSON reports of the Speicherfresser command line (<c>speicherfresser folders &lt;ziel&gt; --json</c> and
/// optionally <c>speicherfresser files &lt;ziel&gt; --json</c>). The reports are the only contract: no code of
/// Speicherfresser is referenced, so the reader stays on every platform and a changed report fails here, loudly.
/// </summary>
public static class SpeicherfresserReports
{
    /// <param name="foldersJson">The output of <c>folders --json</c>; required.</param>
    /// <param name="filesJson">The output of <c>files --json</c> for the same target; optional.</param>
    /// <param name="requestedTop">The <c>--top</c> given to the scanner, if known: a list of exactly that length may be cut.</param>
    public static DiscoveryInventory Read(string foldersJson, string? filesJson, int? requestedTop = null)
    {
        using var folders = JsonDocument.Parse(foldersJson);
        var root = folders.RootElement;
        Expect(root, "folders");
        var folderList = root.GetProperty("folders").EnumerateArray().Select(f => new InventoryFolder(
            f.GetProperty("path").GetString()!, f.GetProperty("allocated").GetInt64(), f.GetProperty("size").GetInt64(),
            OptionalLong(f, "files"), OptionalLong(f, "folders"), OptionalTime(f, "modified"))).ToList();

        List<InventoryFile>? fileList = null;
        var fileLimit = false;
        if (filesJson is not null)
        {
            using var files = JsonDocument.Parse(filesJson);
            Expect(files.RootElement, "files");
            var target = Target(files.RootElement);
            if (!string.Equals(target, Target(root), StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"The file report is for {target}, the folder report for {Target(root)}.");
            fileList = files.RootElement.GetProperty("files").EnumerateArray().Select(f => new InventoryFile(
                f.GetProperty("path").GetString()!, f.GetProperty("allocated").GetInt64(), f.GetProperty("size").GetInt64(),
                OptionalTime(f, "modified"), f.TryGetProperty("links", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 1)).ToList();
            var targetFiles = OptionalLong(files.RootElement.GetProperty("target"), "files");
            fileLimit = targetFiles > fileList.Count;
        }

        var scan = root.GetProperty("scan");
        var targetFolders = OptionalLong(root.GetProperty("target"), "folders");
        var folderLimit = requestedTop is { } top ? folderList.Count >= top : targetFolders > folderList.Count + 1;
        return new DiscoveryInventory(
            new InventoryScan(
                scan.TryGetProperty("source", out var s) ? s.GetString() ?? "unknown" : "unknown",
                Target(root),
                OptionalTime(scan, "takenUtc") ?? OptionalTime(scan, "taken"),
                OptionalLong(scan, "skippedEntries"),
                Strings(scan, "unreadable"),
                Strings(scan, "notes"),
                folderLimit,
                fileLimit),
            folderList, fileList);
    }

    private static void Expect(JsonElement root, string command)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("command", out var c) || c.GetString() != command
            || !root.TryGetProperty(command, out var list) || list.ValueKind != JsonValueKind.Array)
            throw new FormatException($"Not a Speicherfresser '{command} --json' report.");
    }

    private static string Target(JsonElement root) => root.GetProperty("target").GetProperty("path").GetString()!;

    private static long OptionalLong(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static DateTimeOffset? OptionalTime(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t : null;

    private static IReadOnlyList<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ToString()).ToList()
            : [];
}
