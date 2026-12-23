using SmartFileOrganizer.Domain.Models;

namespace SmartFileOrganizer.Domain.Interfaces;

public record ScanProgress(
    long JobId,
    long ProcessedFiles,
    long TotalFiles,
    long ProcessedDirectories,
    string CurrentPath,
    int ErrorCount
);

public interface IScanEngine
{
    /// <summary>
    /// Run (or resume) the given scan job.
    /// Reports live progress via <paramref name="progress"/>.
    /// Throws OperationCanceledException when cancelled, and <see cref="ScanRootUnreachableException"/> when the
    /// root of a job to resume is not there.
    /// </summary>
    Task RunAsync(ScanJob job, IProgress<ScanProgress> progress, CancellationToken ct);
}

/// <summary>The root of a scan to resume cannot be reached (drive not connected, share away); nothing was read or stored.</summary>
public sealed class ScanRootUnreachableException(string root)
    : Exception($"{root} cannot be reached; connect the drive and resume the scan.");
