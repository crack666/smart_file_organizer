using SmartFileOrganizer.Application.Sensitivity;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Interfaces;
using SmartFileOrganizer.Domain.Models;

namespace SmartFileOrganizer.Scanning.Engine;

public class ScopedRefreshService : IScopedRefreshService
{
    private readonly IScanJobRepository _jobRepo;
    private readonly IFileRepository _fileRepo;
    private readonly IDirectoryRepository _dirRepo;
    private readonly IFileSystemAccessor _fs;

    public ScopedRefreshService(
        IScanJobRepository jobRepo,
        IFileRepository fileRepo,
        IDirectoryRepository dirRepo,
        IFileSystemAccessor fs)
    {
        _jobRepo = jobRepo;
        _fileRepo = fileRepo;
        _dirRepo = dirRepo;
        _fs = fs;
    }

    public async Task<DirectoryNode> RefreshDirectoryAsync(long jobId, string directoryPath, CancellationToken ct = default)
    {
        var job = await _jobRepo.GetByIdAsync(jobId, ct)
            ?? throw new InvalidOperationException($"Job {jobId} not found.");

        var dir = await _dirRepo.GetByPathAsync(jobId, directoryPath, ct)
            ?? throw new InvalidOperationException($"Directory '{directoryPath}' is not part of job {jobId}.");

        if (!_fs.DirectoryExists(directoryPath))
            throw new DirectoryNotFoundException($"Directory '{directoryPath}' does not exist anymore.");

        // A link is not entered by a rescan either: its content belongs to its target.
        if (_fs.GetLink(directoryPath) is { } link)
            throw new InvalidOperationException($"Directory '{directoryPath}' is a link ({HeuristicsEngine.DescribeLink(link)}) and is not entered.");

        var refreshedFiles = BuildDirectFileNodes(job, dir, directoryPath).ToList();
        var subfolders = _fs.ListDirectories(directoryPath);
        // Subfolders are not entered here. Below a folder the scan could not read none has a row, so each is stored as
        // not read; otherwise the error would be gone with everything below it still unknown.
        var unread = dir.DirStatus == DirectoryStatus.Error ? await UnreadSubfoldersAsync(job, dir, subfolders, ct) : [];
        await _fileRepo.ReplaceDirectoryFilesAsync(jobId, directoryPath, refreshedFiles, ct);

        dir.DirectFileCount = refreshedFiles.Count;
        dir.TotalSize = refreshedFiles.Sum(f => f.Size);
        dir.SubdirCount = subfolders
            .Count(p => !Path.GetFileName(p).StartsWith(".", StringComparison.Ordinal));
        // Shallow says that nothing below was read, which a rescan of the direct files does not change.
        if (dir.DirStatus != DirectoryStatus.Shallow || subfolders.Count == 0)
        {
            dir.DirStatus = DirectoryStatus.Scanned;
            dir.DirReason = "Manual directory rescan";
        }
        dir.ScanErrorCause = null;
        dir.ScannedAt = DateTime.UtcNow;
        // The open subfolders first: a cut-off rescan then still shows the error of the folder itself.
        if (unread.Count > 0)
            await _dirRepo.InsertBatchAsync(unread, ct);
        await _dirRepo.UpdateAsync(dir, ct);

        return dir;
    }

    private async Task<List<DirectoryNode>> UnreadSubfoldersAsync(
        ScanJob job, DirectoryNode dir, IReadOnlyList<string> subfolders, CancellationToken ct)
    {
        var rows = new List<DirectoryNode>();
        foreach (var path in subfolders)
        {
            if (await _dirRepo.GetByPathAsync(job.Id, path, ct) is not null) continue;
            var link = _fs.GetLink(path);
            rows.Add(new DirectoryNode
            {
                JobId = job.Id,
                FullPath = path,
                Name = _fs.GetFileName(path),
                ParentPath = dir.FullPath,
                RootPath = job.RootPath,
                RelativePath = _fs.GetRelativePath(job.RootPath, path),
                Depth = dir.Depth + 1,
                DirStatus = link is null ? DirectoryStatus.Error : DirectoryStatus.Link,
                DirReason = link is null
                    ? "Not read yet: the scan could not read the folder above; rescan this folder, or scan the drive again"
                    : $"Link: {HeuristicsEngine.DescribeLink(link)}",
                ScanErrorCause = link is null ? ScanErrorCause.IoError.ToCode() : null,
                LinkKind = link?.Kind.ToCode(),
                LinkTarget = link?.Target,
                ScannedAt = DateTime.UtcNow
            });
        }
        return rows;
    }

    public async Task<FileNode> RefreshFileAsync(long jobId, long fileNodeId, CancellationToken ct = default)
    {
        var job = await _jobRepo.GetByIdAsync(jobId, ct)
            ?? throw new InvalidOperationException($"Job {jobId} not found.");

        var file = await _fileRepo.GetByIdAsync(fileNodeId, ct)
            ?? throw new InvalidOperationException($"File node {fileNodeId} not found.");

        if (file.JobId != jobId)
            throw new InvalidOperationException($"File node {fileNodeId} does not belong to job {jobId}.");

        if (!_fs.FileExists(file.FullPath))
            throw new FileNotFoundException("The selected file does not exist anymore.", file.FullPath);

        file.Name = _fs.GetFileName(file.FullPath);
        file.ParentPath = _fs.GetDirectoryName(file.FullPath) ?? file.ParentPath;
        file.RelativePath = _fs.GetRelativePath(job.RootPath, file.FullPath);
        file.RelativeDir = _fs.GetRelativePath(job.RootPath, file.ParentPath);
        ReadSize(file);
        file.Extension = _fs.GetExtension(file.FullPath);
        file.FileType = FileTypeDetector.Detect(file.Extension);
        file.Status = FileNodeStatus.Discovered;
        file.ScannedAt = DateTime.UtcNow;
        SensitiveFileRules.Apply(file, job.StructureOnly ? null : maxBytes => _fs.ReadPrefix(file.FullPath, maxBytes));

        await _fileRepo.UpdateMetadataAsync(file, ct);
        return file;
    }

    /// <summary>Size and modification time of the file, or the cause why they could not be read (never a silent 0).</summary>
    private void ReadSize(FileNode file)
    {
        try
        {
            file.Size = _fs.GetFileSize(file.FullPath);
            file.LastWriteTime = _fs.GetLastWriteTime(file.FullPath);
            file.ScanErrorCause = null;
            file.ScanError = null;
        }
        catch (Exception ex) when (ScanErrorCauses.IsReadError(ex))
        {
            file.Size = 0;
            file.ScanErrorCause = ScanErrorCauses.Of(ex).ToCode();
            file.ScanError = ex.Message;
        }
    }

    private IEnumerable<FileNode> BuildDirectFileNodes(ScanJob job, DirectoryNode dir, string directoryPath)
    {
        // ListFiles throws for an unreadable folder: a failed rescan must not store it as empty.
        foreach (var filePath in _fs.ListFiles(directoryPath))
        {
            if (_fs.GetLink(filePath) != null)
                continue;   // a link is no content; the scan records it in file_links
            var ext = _fs.GetExtension(filePath);
            var node = new FileNode
            {
                JobId = job.Id,
                FullPath = filePath,
                Name = _fs.GetFileName(filePath),
                ParentPath = directoryPath,
                RootPath = job.RootPath,
                RelativePath = _fs.GetRelativePath(job.RootPath, filePath),
                RelativeDir = _fs.GetRelativePath(job.RootPath, directoryPath),
                Depth = dir.Depth + 1,
                Extension = ext,
                FileType = FileTypeDetector.Detect(ext),
                Status = FileNodeStatus.Discovered,
                ScannedAt = DateTime.UtcNow
            };
            ReadSize(node);
            SensitiveFileRules.Apply(node, job.StructureOnly ? null : maxBytes => _fs.ReadPrefix(filePath, maxBytes));
            yield return node;
        }
    }
}