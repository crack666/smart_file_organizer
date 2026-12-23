using System.Diagnostics;
using SmartFileOrganizer.Desktop.Services;

namespace SmartFileOrganizer.Desktop.Tests;

/// <summary>
/// What "Öffnen" hands to the operating system. The files come from old media, so nothing that could run as a program is
/// started. Nothing here starts anything: the launcher gets a recorder in place of <see cref="Process.Start(ProcessStartInfo)"/>.
/// </summary>
public sealed class ShellLauncherTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"sfo_shell_{Guid.NewGuid():N}")).FullName;
    private readonly List<ProcessStartInfo> _started = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("Rechnung.pdf.exe")]
    [InlineData("start.bat")]
    [InlineData("start.cmd")]
    [InlineData("old.com")]
    [InlineData("holiday.SCR")]
    [InlineData("macro.vbs")]
    [InlineData("script.js")]
    [InlineData("script.ps1")]
    [InlineData("tool.py")]
    [InlineData("app.jar")]
    [InlineData("app.desktop")]
    [InlineData("run.sh")]
    [InlineData("page.hta")]
    [InlineData("Rechnung.pdf.lnk")]
    [InlineData("site.url")]
    [InlineData("disk.iso")]
    [InlineData("form.docm")]
    [InlineData("no-extension")]
    public void Open_NeverStartsWhatCouldRun_ItShowsTheFileInItsFolder(string name)
    {
        var file = Make(name);
        Assert.False(Launcher().Open(file));
        Assert.DoesNotContain(_started, s => s.FileName == file || s.ArgumentList.Contains(file) && !s.ArgumentList.Contains("-R"));
        if (OperatingSystem.IsWindows())
        {
            var shown = Assert.Single(_started);
            Assert.Equal("explorer.exe", Path.GetFileName(shown.FileName));
            Assert.True(Path.IsPathFullyQualified(shown.FileName));
            Assert.StartsWith("/select,", shown.Arguments);
        }
    }

    [Theory]
    [InlineData("Rechnung.pdf")]
    [InlineData("IMG_1.JPG")]
    [InlineData("clip.mp4")]
    [InlineData("song.mp3")]
    [InlineData("brief.doc")]
    [InlineData("notes.txt")]
    [InlineData("photos.zip")]
    public void Open_HandsContentToTheStandardProgram(string name)
    {
        var file = Make(name);
        Assert.True(Launcher().Open(file));
        var started = Assert.Single(_started);
        Assert.True(started.FileName == file || started.ArgumentList.Contains(file));
    }

    [Fact]
    public void Open_AFolder_IsShownInTheFileManager()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Programm.exe")).FullName;
        Assert.True(Launcher().Open(folder));
        Assert.NotEqual(folder, Assert.Single(_started).FileName);
    }

    private ShellLauncher Launcher() => new(_started.Add);

    private string Make(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "invented test content, no program");
        return path;
    }
}
