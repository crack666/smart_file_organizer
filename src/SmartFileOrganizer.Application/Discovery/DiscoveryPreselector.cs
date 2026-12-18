namespace SmartFileOrganizer.Application.Discovery;

/// <summary>
/// Why a folder is proposed: <c>personal</c> (documents or photos of its own, chosen by count, not by bytes),
/// <c>bulk</c> (archives, disk images or videos of its own) or <c>size</c> (the largest of the rest).
/// </summary>
public static class DiscoveryLanes
{
    public const string Personal = "personal";
    public const string Bulk = "bulk";
    public const string Size = "size";
}

/// <summary>A folder proposed for a full <c>sfo scan</c>, with the reasons, all from metadata.</summary>
/// <param name="Files">Files below the folder, from the inventory.</param>
/// <param name="Covers">Other selected folders below this one, merged into it because a scan reaches them anyway.</param>
public sealed record DiscoveryCandidate(string Path, string Lane, long Allocated, long Files, IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Covers);

/// <summary>A folder left to the technical clean-up (<c>speicherfresser-audit</c>): its name says cache, build or dependency.</summary>
public sealed record DiscoverySkipped(string Path, long Allocated, long Files, string Reason);

/// <summary>The proposal. Nothing in it is a verdict on content; it only says where a full scan is worth its time.</summary>
/// <param name="Gaps">What the inventory cannot say: unreadable folders, cut lists, missing file list, age.</param>
/// <param name="FilesSelected">Files below the candidates, each counted once.</param>
public sealed record DiscoveryResult(IReadOnlyList<DiscoveryCandidate> Candidates, IReadOnlyList<DiscoverySkipped> Technical,
    IReadOnlyList<string> Gaps, long FilesTotal, long FilesSelected, long AllocatedTotal, long AllocatedSelected);

public sealed record DiscoveryOptions
{
    /// <summary>How many folders to propose at most.</summary>
    public int Slots { get; init; } = 20;

    /// <summary>The share of slots kept for the personal lane, so small documents never compete against bytes.</summary>
    public double PersonalShare { get; init; } = 0.5;

    /// <summary>Own bytes of archives, disk images and videos from which a folder enters the bulk lane.</summary>
    public long BulkMinBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>An inventory older than this gets a gap line.</summary>
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>
/// Read-only preselection over a metadata inventory (https://github.com/crack666/smart_file_organizer/issues/130).
/// The rules, in order: folders named like caches, builds or dependencies go to the technical list, never to a scan;
/// the personal lane takes folders with documents or photos of their own, ranked by how many, with a fixed share of
/// the slots; the bulk lane takes folders with large archives, disk images or videos; the remaining slots go by
/// bytes. Selected folders below another selected one are merged into it. Opens no file, changes nothing.
/// </summary>
public static class DiscoveryPreselector
{
    private static readonly HashSet<string> TechnicalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "__pycache__", ".venv", "venv", ".cache", "cache", "caches", "cache2", "code cache",
        "gpucache", "shadercache", "dxcache", "nvidia corporation", "obj", ".gradle", ".nuget", ".m2", "site-packages",
        ".pytest_cache", ".mypy_cache", ".tox", "target", "temp", "tmp", "$recycle.bin", "system volume information",
        "winsxs"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".odt", ".rtf", ".txt", ".md", ".xls", ".xlsx", ".ods", ".csv", ".ppt", ".pptx", ".odp",
        ".eml", ".msg", ".pages", ".numbers", ".key", ".tex"
    };

    private static readonly HashSet<string> PhotoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".heic", ".heif", ".gif", ".tif", ".tiff", ".bmp", ".webp", ".cr2", ".cr3", ".nef",
        ".arw", ".dng", ".orf", ".rw2", ".raf"
    };

    private static readonly HashSet<string> BulkExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".iso", ".img", ".vhd", ".vhdx", ".vmdk", ".vdi", ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".bz2",
        ".mp4", ".mov", ".avi", ".mkv", ".m2ts", ".mts", ".wmv", ".mpg", ".mpeg"
    };

    private sealed class Own
    {
        public int Documents;
        public int Photos;
        public long BulkBytes;
        public int BulkFiles;
        public int HardLinked;
    }

    public static DiscoveryResult Select(DiscoveryInventory inventory, DiscoveryOptions? options = null, DateTimeOffset? now = null)
    {
        options ??= new DiscoveryOptions();
        if (options.Slots < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "At least one slot.");

        var gaps = Gaps(inventory, options, now ?? DateTimeOffset.UtcNow);
        var target = Trim(inventory.Scan.Target);
        var hidden = inventory.Files?.Count(f => TechnicalSegment(f.Path, target) is not null
            && (DocumentExtensions.Contains(Path.GetExtension(f.Path)) || PhotoExtensions.Contains(Path.GetExtension(f.Path)))) ?? 0;
        if (hidden > 0)
            gaps.Add($"{hidden} document or photo file(s) lie below folders named like caches or builds and are not proposed; see the technical list");
        var folders = inventory.Folders
            .Where(f => !string.Equals(Trim(f.Path), target, StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => Trim(f.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First() with { Path = g.Key })
            .ToList();

        var own = OwnFiles(inventory.Files);
        var technical = new List<DiscoverySkipped>();
        var open = new List<InventoryFolder>();
        foreach (var folder in folders)
        {
            var name = TechnicalSegment(folder.Path, target);
            if (name is null)
                open.Add(folder);
            else if (string.Equals(Name(folder.Path), name, StringComparison.OrdinalIgnoreCase))
                technical.Add(new DiscoverySkipped(folder.Path, folder.Allocated, folder.Files,
                    $"named '{name}': cache, build or dependency; left to the technical clean-up"));
        }

        var chosen = new Dictionary<string, (InventoryFolder Folder, string Lane, List<string> Reasons)>(StringComparer.OrdinalIgnoreCase);
        var personalSlots = (int)Math.Ceiling(options.Slots * options.PersonalShare);

        // Personal lane: count of own documents and photos decides, never bytes.
        var personal = open
            .Select(f => (Folder: f, Own: own.GetValueOrDefault(f.Path)))
            .Where(x => x.Own is { } o && o.Documents + o.Photos > 0)
            .OrderByDescending(x => x.Own!.Documents * 3 + x.Own.Photos)
            .ThenByDescending(x => x.Folder.Modified ?? DateTimeOffset.MinValue)
            .ThenBy(x => x.Folder.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var (folder, o) in personal.Take(personalSlots))
            chosen[folder.Path] = (folder, DiscoveryLanes.Personal, [OwnReason(o!)]);

        // Bulk lane, then size: what is left, by bytes.
        var rest = options.Slots - chosen.Count;
        var bulk = open
            .Where(f => !chosen.ContainsKey(f.Path) && own.GetValueOrDefault(f.Path) is { } o && o.BulkBytes >= options.BulkMinBytes)
            .OrderByDescending(f => own[f.Path].BulkBytes)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, rest / 2))
            .ToList();
        foreach (var folder in bulk)
        {
            var o = own[folder.Path];
            chosen[folder.Path] = (folder, DiscoveryLanes.Bulk,
                [$"{o.BulkFiles} archive, disk image or video file(s) of its own, {Gib(o.BulkBytes)}; content not checked"]);
        }

        // Personal folders that did not fit the reserved share still beat pure size.
        foreach (var (folder, o) in personal.Skip(personalSlots))
        {
            if (chosen.Count >= options.Slots)
                break;
            chosen[folder.Path] = (folder, DiscoveryLanes.Personal, [OwnReason(o!)]);
        }

        // Size: leaves first, so a large parent does not swallow the drive; counted without the technical folders
        // below, so the parent of a cache does not come back in through its bytes.
        var hasChild = new HashSet<string>(open.Select(f => Parent(f.Path)).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        // What a folder holds besides technical folders and folders already chosen below it: the bytes and files of the
        // topmost of those are taken off each of their ancestors, one walk up per entry.
        var taken = technical.Select(t => (t.Path, t.Allocated, t.Files))
            .Concat(chosen.Values.Select(c => (c.Folder.Path, c.Folder.Allocated, c.Folder.Files)))
            .ToList();
        var takenPaths = new HashSet<string>(taken.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
        var off = new Dictionary<string, (long Allocated, long Files)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in taken.Where(t => !Ancestors(t.Path).Any(takenPaths.Contains)))
        {
            foreach (var ancestor in Ancestors(entry.Path))
            {
                var o = off.GetValueOrDefault(ancestor);
                off[ancestor] = (o.Allocated + entry.Allocated, o.Files + entry.Files);
            }
        }
        (long Allocated, long Files) Remaining(InventoryFolder f)
        {
            var o = off.GetValueOrDefault(f.Path);
            return (f.Allocated - o.Allocated, f.Files - o.Files);
        }
        foreach (var (folder, remaining) in open.Where(f => !chosen.ContainsKey(f.Path))
                     .Select(f => (Folder: f, Remaining: Remaining(f)))
                     .Where(x => x.Remaining.Files > 0 && x.Remaining.Allocated > 0)
                     .OrderBy(x => hasChild.Contains(x.Folder.Path) ? 1 : 0)
                     .ThenByDescending(x => x.Remaining.Allocated)
                     .ThenBy(x => x.Folder.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (chosen.Count >= options.Slots)
                break;
            chosen[folder.Path] = (folder, DiscoveryLanes.Size,
                [$"{Gib(remaining.Allocated)} occupied" + (remaining.Allocated < folder.Allocated ? " besides technical and already proposed folders" : string.Empty)]);
        }

        foreach (var (path, entry) in chosen)
        {
            if (own.GetValueOrDefault(path) is { HardLinked: > 0 } o)
                entry.Reasons.Add($"{o.HardLinked} hard-linked file(s): occupied bytes counted once by the scanner");
        }

        // Merge a selected folder into a selected ancestor: the scan of the ancestor reaches it anyway.
        var candidates = new List<DiscoveryCandidate>();
        foreach (var (path, entry) in chosen.OrderBy(c => c.Key.Length))
        {
            var parent = candidates.FirstOrDefault(c => IsBelow(path, c.Path));
            if (parent is not null)
            {
                ((List<string>)parent.Covers).Add(path);
                ((List<string>)parent.Reasons).Add($"includes {Relative(path, parent.Path)} ({entry.Lane}): {string.Join("; ", entry.Reasons)}");
                continue;
            }
            candidates.Add(new DiscoveryCandidate(path, entry.Lane, entry.Folder.Allocated, entry.Folder.Files, entry.Reasons, new List<string>()));
        }

        // A technical folder below a candidate is still reached by its scan; the scan rules of sfo skip it there.
        var ordered = candidates
            .OrderBy(c => c.Lane switch { DiscoveryLanes.Personal => 0, DiscoveryLanes.Bulk => 1, _ => 2 })
            .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var allocatedTotal = inventory.Folders.FirstOrDefault(f => string.Equals(Trim(f.Path), target, StringComparison.OrdinalIgnoreCase))?.Allocated
                             ?? folders.Where(f => Parent(f.Path) is { } p && string.Equals(p, target, StringComparison.OrdinalIgnoreCase)).Sum(f => f.Allocated);
        var filesTotal = inventory.Files?.Count ?? folders.Where(f => Parent(f.Path) is { } p && string.Equals(p, target, StringComparison.OrdinalIgnoreCase)).Sum(f => f.Files);
        return new DiscoveryResult(ordered,
            technical.OrderByDescending(t => t.Allocated).ThenBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList(),
            gaps, filesTotal, ordered.Sum(c => c.Files), allocatedTotal, ordered.Sum(c => c.Allocated));
    }

    private static List<string> Gaps(DiscoveryInventory inventory, DiscoveryOptions options, DateTimeOffset now)
    {
        var gaps = new List<string>();
        var scan = inventory.Scan;
        foreach (var path in scan.Unreadable)
            gaps.Add($"unreadable, not judged: {path}");
        if (scan.SkippedEntries > 0)
            gaps.Add($"{scan.SkippedEntries} entries skipped by the scanner");
        if (inventory.Files is null)
            gaps.Add("no file list: the personal and bulk lanes are empty, only names and bytes decide; small documents are not seen");
        else if (scan.FileLimit)
            gaps.Add("the file list is cut: folders whose files are missing from it can only enter by bytes");
        if (scan.FolderLimit)
            gaps.Add("the folder list may be cut: small folders below the limit are not in the inventory");
        if (scan.TakenUtc is { } taken && now - taken > options.MaxAge)
            gaps.Add($"inventory taken {taken:yyyy-MM-dd HH:mm} UTC, older than {options.MaxAge.TotalHours:0} h: measure again before acting");
        if (scan.Source == "dir")
            gaps.Add("scanner source 'dir': occupied bytes estimated, hard links counted per name, junctions not reported");
        return gaps;
    }

    private static Dictionary<string, Own> OwnFiles(IReadOnlyList<InventoryFile>? files)
    {
        var own = new Dictionary<string, Own>(StringComparer.OrdinalIgnoreCase);
        if (files is null)
            return own;
        foreach (var file in files)
        {
            if (Parent(Trim(file.Path)) is not { } parent)
                continue;
            if (!own.TryGetValue(parent, out var o))
                own[parent] = o = new Own();
            var ext = Path.GetExtension(file.Path);
            if (DocumentExtensions.Contains(ext))
                o.Documents++;
            else if (PhotoExtensions.Contains(ext))
                o.Photos++;
            else if (BulkExtensions.Contains(ext))
            {
                o.BulkFiles++;
                o.BulkBytes += file.Allocated;
            }
            if (file.Links > 1)
                o.HardLinked++;
        }
        return own;
    }

    private static string OwnReason(Own o) =>
        (o.Documents, o.Photos) switch
        {
            (> 0, > 0) => $"{o.Documents} document(s) and {o.Photos} photo(s) of its own",
            (> 0, _) => $"{o.Documents} document(s) of its own",
            _ => $"{o.Photos} photo(s) of its own"
        };

    /// <summary>The first technical folder name between the target and the path, or null.</summary>
    private static string? TechnicalSegment(string path, string target)
    {
        var relative = IsBelow(path, target) ? path[(target.Length + 1)..] : path;
        foreach (var segment in relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TechnicalNames.Contains(segment))
                return segment;
        }
        return null;
    }

    private static string Trim(string path) => path.Length > 3 ? path.TrimEnd('\\', '/') : path;

    private static string Name(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    private static string? Parent(string path)
    {
        var cut = path.LastIndexOfAny(['\\', '/']);
        if (cut <= 0 || cut == path.Length - 1)
            return null;   // a root such as C:\ or /
        return Trim(path[..cut] + (cut == 2 && path[1] == ':' ? "\\" : string.Empty));
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        for (var p = Parent(path); p is not null; p = Parent(p))
            yield return p;
    }

    private static bool IsBelow(string path, string ancestor) =>
        path.Length > ancestor.Length + 1
        && path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase)
        && (path[ancestor.Length] is '\\' or '/' || ancestor.EndsWith('\\') || ancestor.EndsWith('/'));

    private static string Relative(string path, string ancestor) => path[(ancestor.Length + 1)..];

    private static string Gib(long bytes) =>
        bytes >= 1L << 30
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.0} GiB")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.0} MiB");
}
