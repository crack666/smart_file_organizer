using System.Diagnostics;

namespace SmartFileOrganizer.Desktop.Services;

/// <summary>Hands a file to the operating system: open it with its default program, or show it in the file manager.</summary>
public interface IShellLauncher
{
    /// <summary>
    /// Opens a file with the program the system has for it, a folder in the file manager. A file that is not plainly
    /// content (<see cref="ShellLauncher.IsSafeToOpen"/>) is only shown in its folder.
    /// </summary>
    /// <returns>False when the file was not opened: it is gone, or it could run as a program.</returns>
    bool Open(string path);

    /// <summary>Shows the file in its folder in the file manager (a folder: the folder itself).</summary>
    void Reveal(string path);
}

/// <summary>
/// <see cref="IShellLauncher"/> through the shell of the platform: the default program and Explorer on Windows,
/// <c>open</c> on macOS, <c>xdg-open</c> elsewhere (which cannot select a file, so it opens the folder).
/// </summary>
public sealed class ShellLauncher : IShellLauncher
{
    private readonly Action<ProcessStartInfo> _start;

    public ShellLauncher() : this(Start)
    {
    }

    /// <summary>Tests record the start instead of starting a program.</summary>
    public ShellLauncher(Action<ProcessStartInfo> start) => _start = start;

    /// <summary>
    /// The formats "Öffnen" hands to their standard program: pictures, films, sound, documents, plain data and archives.
    /// A list of what is opened, not of what is refused: the files come from old media, and a system knows more kinds of
    /// programs, scripts and links than any list of ours. Left out on purpose: web pages and SVG (they carry scripts),
    /// Office files with macros by format, disk images, source code.
    /// </summary>
    private static readonly HashSet<string> Content = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif", ".avif", ".ico", ".psd",
        ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg", ".mts", ".m2ts", ".3gp", ".vob", ".ogv",
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".oga", ".m4a", ".wma", ".opus", ".aif", ".aiff", ".mid", ".midi", ".amr",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pps", ".pptx", ".ppsx", ".odt", ".ods", ".odp", ".rtf", ".epub", ".eml", ".msg",
        ".txt", ".md", ".csv", ".tsv", ".log", ".json", ".xml", ".yaml", ".yml", ".ics", ".vcf", ".srt",
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz"
    };

    /// <summary>Whether <paramref name="path"/> is a folder or a file "Öffnen" may hand to its standard program.</summary>
    public static bool IsSafeToOpen(string path) => Directory.Exists(path) || Content.Contains(Path.GetExtension(path));

    public bool Open(string path)
    {
        if (Directory.Exists(path))
        {
            Reveal(path);
            return true;
        }
        if (!File.Exists(path)) return false;
        if (!IsSafeToOpen(path))
        {
            Reveal(path);
            return false;
        }
        if (OperatingSystem.IsWindows())
            _start(new ProcessStartInfo(path) { UseShellExecute = true });
        else
            _start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { ArgumentList = { path } });
        return true;
    }

    /// <summary>Explorer by its full path: the name alone would also be looked for in the current folder.</summary>
    private static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    public void Reveal(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (File.Exists(path))
                _start(new ProcessStartInfo(Explorer, $"/select,\"{path}\""));
            else if (Directory.Exists(path))
                _start(new ProcessStartInfo(Explorer, $"\"{path}\""));
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            if (File.Exists(path) || Directory.Exists(path))
                _start(new ProcessStartInfo("open") { ArgumentList = { "-R", path } });
            return;
        }
        var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (folder is not null && Directory.Exists(folder))
            _start(new ProcessStartInfo("xdg-open") { ArgumentList = { folder } });
    }

    private static void Start(ProcessStartInfo info)
    {
        try
        {
            using var _ = Process.Start(info);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Debug.WriteLine($"[ShellLauncher] {info.FileName}: {ex.Message}");
        }
    }
}
