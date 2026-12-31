namespace SmartFileOrganizer.Application.Plans;

/// <summary>
/// Where a path leads once the links and junctions on the way are followed: a folder of a library can be a link into the
/// source, and then a target lies in the library by its name only. Reads the attributes of the folders on the way, once
/// per folder and instance; parts that do not exist yet stay as they are.
/// </summary>
public sealed class RealPlace
{
    private const int MaxLinks = 40;

    private readonly Dictionary<string, string> _folders = new(StringComparer.Ordinal);

    public string Of(string path)
    {
        try
        {
            var full = PlanChecks.Normalize(path);
            return IsRemote(full) ? full : Resolve(full, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    private string Resolve(string path, int links)
    {
        if (Path.GetDirectoryName(path) is not { Length: > 0 } parent) return path;
        if (_folders.TryGetValue(path, out var known)) return known;

        var here = Path.Combine(Resolve(parent, links), Path.GetFileName(path));
        var info = new DirectoryInfo(here);
        if (links < MaxLinks && info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            && info.LinkTarget is { Length: > 0 } target && !target.Contains("Volume{", StringComparison.OrdinalIgnoreCase))
        {
            if (target.StartsWith(@"\??\", StringComparison.Ordinal)) target = target[4..];
            here = Resolve(PlanChecks.Normalize(Path.Combine(Path.GetDirectoryName(here)!, target)), links + 1);
        }
        return _folders[path] = here;
    }

    /// <summary>A junction on a share names a folder of the server, not one of this machine.</summary>
    private static bool IsRemote(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        return Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
    }
}
