using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Models;
using SmartFileOrganizer.Infrastructure.Persistence;

namespace SmartFileOrganizer.Application.Tests;

/// <summary>Findings of the deep check of 23.12.2026 (https://github.com/crack666/smart_file_organizer/issues/151) around the file rows.</summary>
public sealed class LargeFolderAndResetTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"sfo_rows_{Guid.NewGuid():N}")).FullName;
    private readonly DatabaseContext _db;
    private readonly FileRepository _files;
    private readonly DirectoryRepository _dirs;
    private long _jobId;

    public LargeFolderAndResetTests()
    {
        Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;
        _db = new DatabaseContext(Path.Combine(_dir, "data.db"), NullLogger<DatabaseContext>.Instance);
        _db.InitializeAsync().GetAwaiter().GetResult();
        _files = new FileRepository(_db);
        _dirs = new DirectoryRepository(_db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<IReadOnlyList<FileNode>> FolderAsync(int count)
    {
        _jobId = (await new ScanJobRepository(_db).CreateAsync(new ScanJob
        {
            RootPath = _dir, Status = JobStatus.Completed, CreatedAt = DateTime.UtcNow
        })).Id;
        await _dirs.InsertBatchAsync([new DirectoryNode
        {
            JobId = _jobId, FullPath = _dir, Name = "folder", ParentPath = Path.GetDirectoryName(_dir)!, RootPath = _dir,
            RelativePath = ".", DirStatus = DirectoryStatus.Scanned, ScannedAt = DateTime.UtcNow
        }]);
        await _files.InsertBatchAsync(Enumerable.Range(0, count).Select(i => new FileNode
        {
            JobId = _jobId, FullPath = Path.Combine(_dir, $"f{i:000000}.txt"), Name = $"f{i:000000}.txt", ParentPath = _dir, RootPath = _dir,
            RelativePath = $"f{i:000000}.txt", RelativeDir = ".", Extension = ".txt", FileType = FileType.Document, Size = 10,
            LastWriteTime = DateTime.UtcNow, ScannedAt = DateTime.UtcNow
        }));
        return await _files.GetByTypeAsync(_jobId, FileType.Document);
    }

    /// <summary>SQLite takes at most 32,766 parameters per statement; a folder of a camera or a mail store holds more files.</summary>
    [Fact]
    public async Task AFolderWithMoreFilesThanParameters_IsReadMarkedAndExported()
    {
        const int count = 33_000;
        var ids = (await FolderAsync(count)).Select(f => f.Id).ToList();

        Assert.Equal(count, (await _files.GetByDirectoryAsync(_jobId, _dir)).Count);
        await _files.MarkAsProcessingAsync(ids);
        await _files.ResetStaleProcessingAsync(_jobId);
        await _files.MarkAsSkippedAsync(ids);
        Assert.All(await _files.GetByDirectoryAsync(_jobId, _dir), f => Assert.Equal(FileNodeStatus.Skipped, f.Status));
        Assert.Equal(count, await new ScanExportService(_dirs, _files).ExportJobToFileAsync(_jobId, Path.Combine(_dir, "out.csv")));
    }

    /// <summary>A CSV export that fails leaves the file of the earlier export as it was.</summary>
    [Fact]
    public async Task AFailedCsvExport_KeepsTheEarlierFile()
    {
        await FolderAsync(3);
        var target = Path.Combine(_dir, "liste.csv");
        File.WriteAllText(target, "the earlier export");
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ScanExportService(_dirs, _files).ExportJobToFileAsync(_jobId, target, null, stop.Token));

        Assert.Equal("the earlier export", File.ReadAllText(target));
        Assert.Equal(["liste.csv"], Directory.GetFiles(_dir, "liste*").Select(Path.GetFileName));
    }

    /// <summary>Taking a correction back gives the file the state it has without one: never judged stays to be judged.</summary>
    [Fact]
    public async Task ResetReview_OfAFileNoModelJudged_LeavesItToBeJudged()
    {
        var files = await FolderAsync(4);
        var results = new ClassificationRepository(_db);
        await results.UpsertAsync(new FileClassification { FileNodeId = files[1].Id, Category = FileCategory.Letter, AnalyzedAt = DateTime.UtcNow, IsAiResult = true });
        await results.UpsertAsync(new FileClassification { FileNodeId = files[2].Id, Error = "no answer", AnalyzedAt = DateTime.UtcNow, IsAiResult = true });
        var review = new ReviewService(new UserOverrideRepository(_db), _files);
        foreach (var f in files)
        {
            await review.ApplyOverrideAsync(f.Id, FileCategory.Invoice, null, null);
            await review.ResetReviewAsync(f.Id);
        }

        var after = (await _files.GetByDirectoryAsync(_jobId, _dir)).Select(f => f.Status).ToList();
        Assert.Equal([FileNodeStatus.Discovered, FileNodeStatus.AiAnalyzed, FileNodeStatus.Error, FileNodeStatus.Discovered], after);

        // In a folder kept as a whole, its files are not judged one by one.
        var dir = (await _dirs.GetByPathAsync(_jobId, _dir))!;
        await new DirectoryVerdictRepository(_db).UpsertAsync(new DirectoryVerdict
        {
            DirectoryNodeId = dir.Id, Verdict = DirectoryVerdictKind.Unit, Source = VerdictSource.Rule, JudgedAt = DateTime.UtcNow
        });
        await review.ApplyOverrideAsync(files[0].Id, FileCategory.Invoice, null, null);
        await review.ResetReviewAsync(files[0].Id);
        Assert.Equal(FileNodeStatus.Skipped, (await _files.GetByIdAsync(files[0].Id))!.Status);
    }
}
