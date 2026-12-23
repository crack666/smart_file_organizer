using Microsoft.Extensions.Logging.Abstractions;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Interfaces;
using SmartFileOrganizer.Domain.Models;
using SmartFileOrganizer.Infrastructure;
using SmartFileOrganizer.Infrastructure.Persistence;
using SmartFileOrganizer.Scanning.Engine;

namespace SmartFileOrganizer.Application.Tests;

/// <summary>
/// What a scan did not read must never look read: a person gives a drive away on the word of a finished job. Real folders
/// in a temp folder this test makes; a folder that cannot be read is played by <see cref="BlockedFileSystem"/>.
/// </summary>
public sealed class IncompleteScanTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sfo_incomplete_{Guid.NewGuid():N}");
    private readonly string _root;
    private readonly ScanJobRepository _jobs;
    private readonly FileRepository _files;
    private readonly DirectoryRepository _dirs;
    private readonly PlaceRepository _places;
    private readonly BlockedFileSystem _fs = new();

    public IncompleteScanTests()
    {
        _root = Path.Combine(_dir, "Alt");
        Directory.CreateDirectory(_root);
        var db = new DatabaseContext(Path.Combine(_dir, "data.db"), NullLogger<DatabaseContext>.Instance);
        db.InitializeAsync().GetAwaiter().GetResult();
        _jobs = new ScanJobRepository(db);
        _files = new FileRepository(db);
        _dirs = new DirectoryRepository(db);
        _places = new PlaceRepository(db);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private ScanJobService Service() => new(_jobs,
        new ScanEngine(_fs, _files, _dirs, _jobs, NullLogger<ScanEngine>.Instance, _places), NullLogger<ScanJobService>.Instance, _places);

    private ScopedRefreshService Refresh() => new(_jobs, _files, _dirs, _fs);

    /// <summary>300 folders, of which the last 125 hold a file, so folder rows fill their batch long before file rows do.</summary>
    private void WideTree()
    {
        for (var i = 0; i < 300; i++)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, $"d{i:000}")).FullName;
            if (i % 12 < 5) File.WriteAllText(Path.Combine(folder, "a.txt"), $"{i}");
        }
    }

    /// <summary>Runs the job and pauses it once the folder <paramref name="at"/> was read.</summary>
    private async Task PauseAtAsync(ScanJobService service, long job, string at)
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RunAsync(job, new Now(p => { if (p.CurrentPath.EndsWith(at, StringComparison.Ordinal)) stop.Cancel(); }), stop.Token));
    }

    [Fact]
    public async Task PausedScan_Resumed_HoldsEveryFile()
    {
        WideTree();
        var expected = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Length;
        var service = Service();
        var job = await service.CreateJobAsync(_root);
        await PauseAtAsync(service, job.Id, "d260");

        var done = await service.RunAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(expected, await _files.CountByJobAsync(job.Id));
    }

    [Fact]
    public async Task PausedScan_Resumed_KeepsTheEntriesOfAMoveNotice_Once()
    {
        WideTree();
        var folder = Path.Combine(_root, "d000");
        File.WriteAllText(Path.Combine(folder, MoveNotice.FileName),
            MoveNotice.Render([new MoveNoticeEntry(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1, 1, "weg.txt", Path.Combine(_dir, "lib", "weg.txt"))]));
        var service = Service();
        var job = await service.CreateJobAsync(_root);
        await PauseAtAsync(service, job.Id, "d260");

        await service.RunAsync(job.Id);

        Assert.Single(await _places.GetNoticeEntriesAsync(Path.Combine(folder, "weg.txt")));
    }

    /// <param name="pausedAt">The root (read first): nothing is stored yet; a later folder: a part is.</param>
    [Theory]
    [InlineData("Alt")]
    [InlineData("d260")]
    public async Task Resume_WithTheDriveAway_StaysPaused_AndFinishesWhenItIsBack(string pausedAt)
    {
        WideTree();
        var service = Service();
        var job = await service.CreateJobAsync(_root);
        await PauseAtAsync(service, job.Id, pausedAt);
        Directory.Move(_root, _root + "-away");

        var away = await service.RunAsync(job.Id);
        Assert.Equal(JobStatus.Paused, away.Status);
        Assert.Contains(_root, away.LastError);

        Directory.Move(_root + "-away", _root);
        var done = await service.RunAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Length, await _files.CountByJobAsync(job.Id));
    }

    [Fact]
    public async Task Resume_WithAFolderThatCannotBeListedAnyMore_ReportsTheError()
    {
        WideTree();
        var hidden = Path.Combine(_root, "d001", "unter");
        Directory.CreateDirectory(hidden);
        File.WriteAllText(Path.Combine(hidden, "tief.txt"), "x");
        var service = Service();
        var job = await service.CreateJobAsync(_root);
        await PauseAtAsync(service, job.Id, "d260");
        _fs.Blocked.Add(Path.Combine(_root, "d001"));

        var done = await service.RunAsync(job.Id);

        Assert.True(done.ErrorCount > 0);
        Assert.Equal(DirectoryStatus.Error, (await _dirs.GetByPathAsync(job.Id, Path.Combine(_root, "d001")))!.DirStatus);
    }

    [Fact]
    public async Task RescanOfAnUnreadableFolder_LeavesItsSubfoldersMarkedAsNotRead()
    {
        var locked = Path.Combine(_root, "L");
        Directory.CreateDirectory(Path.Combine(locked, "sub"));
        File.WriteAllText(Path.Combine(locked, "a.txt"), "a");
        File.WriteAllText(Path.Combine(locked, "sub", "b.txt"), "b");
        _fs.Blocked.Add(locked);
        var service = Service();
        var job = await service.CreateJobAsync(_root);
        Assert.Equal(1, (await service.RunAsync(job.Id)).ErrorCount);

        _fs.Blocked.Clear();
        await Refresh().RefreshDirectoryAsync(job.Id, locked);

        var folder = (await _dirs.GetByPathAsync(job.Id, locked))!;
        Assert.Equal(DirectoryStatus.Scanned, folder.DirStatus);
        Assert.Null(folder.ScanErrorCause);
        Assert.Equal(1, (await _dirs.GetScanTotalsAsync(job.Id)).DirectoryErrors);
        Assert.Equal(DirectoryStatus.Error, (await _dirs.GetByPathAsync(job.Id, Path.Combine(locked, "sub")))!.DirStatus);

        // The subfolder is a row of its own, so the person rescans it the same way, and then nothing is open any more.
        await Refresh().RefreshDirectoryAsync(job.Id, Path.Combine(locked, "sub"));
        Assert.Equal(0, (await _dirs.GetScanTotalsAsync(job.Id)).DirectoryErrors);
        Assert.Equal(2, await _files.CountByJobAsync(job.Id));
    }

    [Fact]
    public async Task RootWithATrailingSeparator_GivesTheSameTree_AndIsFoundAgain()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "sub", "a.txt"), "a");
        var service = Service();
        var job = await service.CreateJobAsync(_root + Path.DirectorySeparatorChar);
        await service.RunAsync(job.Id);

        Assert.Equal(_root, (await _jobs.GetByIdAsync(job.Id))!.RootPath);
        var root = Assert.Single(await _dirs.GetRootsAsync(job.Id));
        Assert.Equal(root.FullPath, Assert.Single(await _dirs.GetChildrenAsync(job.Id, root.FullPath)).ParentPath);
        Assert.Equal(job.Id, await _places.GetPreviousJobIdAsync(_root, ScanRole.Source, 0));
    }

    [Fact]
    public async Task PreviousJob_StoredWithATrailingSeparator_IsFound()
    {
        // Jobs from before the separator was cut off keep their root as it was typed.
        var old = await _jobs.CreateAsync(new ScanJob
        {
            RootPath = _root + Path.DirectorySeparatorChar, Role = ScanRole.Source, Status = JobStatus.Completed, CreatedAt = DateTime.UtcNow
        });
        await _jobs.UpdateAsync(old);

        Assert.Equal(old.Id, await _places.GetPreviousJobIdAsync(_root, ScanRole.Source, 0));
    }

    [Fact]
    public void FolderWithAnUnreadableAndAnEmptySubfolder_IsNotCalledEmpty()
    {
        static DirectoryVerdict Child(DirectoryVerdictKind? kind, string rule) => new() { Verdict = kind, Rule = rule, Source = VerdictSource.Rule };

        var verdict = DirectoryVerdictRules.EvaluateFromSubdirectories(new DirectoryNode { Id = 1, FullPath = _root }, new DirectoryProfile(),
            [Child(DirectoryVerdictKind.Empty, "empty"), Child(null, DirectoryVerdictRules.ScanError)]);

        Assert.Null(verdict.Verdict);
        Assert.Null(verdict.Retention);
        Assert.Equal(DirectoryVerdictRules.ScanError, verdict.Rule);
    }

    private sealed class Now(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }

    /// <summary>The real file system, except that the folders in <see cref="Blocked"/> refuse to be listed.</summary>
    private sealed class BlockedFileSystem : FileSystemAccessor, IFileSystemAccessor
    {
        public HashSet<string> Blocked { get; } = new(StringComparer.OrdinalIgnoreCase);

        private void Check(string path)
        {
            if (Blocked.Contains(path)) throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");
        }

        IReadOnlyList<string> IFileSystemAccessor.ListFiles(string path) { Check(path); return ListFiles(path); }
        IReadOnlyList<string> IFileSystemAccessor.ListDirectories(string path) { Check(path); return ListDirectories(path); }
        IEnumerable<string> IFileSystemAccessor.EnumerateDirectories(string path) => Blocked.Contains(path) ? [] : EnumerateDirectories(path);
    }
}
