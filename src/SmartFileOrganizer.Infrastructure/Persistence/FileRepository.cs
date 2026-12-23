using Dapper;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Interfaces;
using SmartFileOrganizer.Domain.Models;

namespace SmartFileOrganizer.Infrastructure.Persistence;

public class FileRepository : IFileRepository
{
    private readonly DatabaseContext _db;

    public FileRepository(DatabaseContext db) => _db = db;

    public async Task InsertBatchAsync(IEnumerable<FileNode> nodes, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        const string sql = """
            INSERT OR IGNORE INTO file_nodes
                (job_id, full_path, name, parent_path, root_path, relative_path,
                 relative_dir, depth, size, last_write_time, extension,
                 file_type, status, scanned_at, sensitive_markers, sensitive_rule, sensitive_rules_version,
                 scan_error_cause, scan_error)
            VALUES
                (@JobId, @FullPath, @Name, @ParentPath, @RootPath, @RelativePath,
                 @RelativeDir, @Depth, @Size, @LastWriteTime, @Extension,
                 @FileType, @Status, @ScannedAt, @SensitiveMarkers, @SensitiveRule, @SensitiveRulesVersion,
                 @ScanErrorCause, @ScanError)
            """;

        await conn.ExecuteAsync(sql, nodes.Select(ToParameters), transaction: tx);
        await tx.CommitAsync(ct);
    }

    public async Task ReplaceDirectoryFilesAsync(long jobId, string parentPath, IEnumerable<FileNode> nodes, CancellationToken ct = default)
    {
        var nodeList = nodes.ToList();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Replaced rows get new ids, so stored comparisons of this job would point at rows that
        // no longer exist. They are dropped as a whole; running the comparison again is cheap
        // because checksums are cached by path.
        // Bundles of the job point at file ids too and are dropped the same way; `sfo bundles build` makes them again.
        // What an executed plan wrote into the library keeps its row and loses the references to what is dropped here.
        const string deleteSql = BundleRepository.DeleteForJobSql + """

            UPDATE library_entries SET comparison_id = NULL
            WHERE comparison_id IN (
                SELECT id FROM comparisons WHERE source_job_id = @jobId OR against_job_id = @jobId
            );

            UPDATE library_entries SET file_node_id = NULL
            WHERE file_node_id IN (
                SELECT id FROM file_nodes WHERE job_id = @jobId AND parent_path = @parentPath
            );

            UPDATE library_entries SET source_file_node_id = NULL
            WHERE source_file_node_id IN (
                SELECT id FROM file_nodes WHERE job_id = @jobId AND parent_path = @parentPath
            );

            DELETE FROM comparison_files
            WHERE comparison_id IN (
                SELECT id FROM comparisons WHERE source_job_id = @jobId OR against_job_id = @jobId
            );

            DELETE FROM comparisons
            WHERE source_job_id = @jobId OR against_job_id = @jobId;

            DELETE FROM user_overrides
            WHERE file_node_id IN (
                SELECT id FROM file_nodes WHERE job_id = @jobId AND parent_path = @parentPath
            );

            DELETE FROM ai_results
            WHERE file_node_id IN (
                SELECT id FROM file_nodes WHERE job_id = @jobId AND parent_path = @parentPath
            );

            DELETE FROM file_nodes
            WHERE job_id = @jobId AND parent_path = @parentPath;
            """;

        await conn.ExecuteAsync(deleteSql, new { jobId, parentPath }, transaction: tx);

        if (nodeList.Count > 0)
        {
            const string insertSql = """
                INSERT INTO file_nodes
                    (job_id, full_path, name, parent_path, root_path, relative_path,
                     relative_dir, depth, size, last_write_time, extension,
                     file_type, status, scanned_at, sensitive_markers, sensitive_rule, sensitive_rules_version,
                 scan_error_cause, scan_error)
                VALUES
                    (@JobId, @FullPath, @Name, @ParentPath, @RootPath, @RelativePath,
                     @RelativeDir, @Depth, @Size, @LastWriteTime, @Extension,
                     @FileType, @Status, @ScannedAt, @SensitiveMarkers, @SensitiveRule, @SensitiveRulesVersion,
                 @ScanErrorCause, @ScanError)
                """;

            await conn.ExecuteAsync(insertSql, nodeList.Select(ToParameters), transaction: tx);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<FileNode?> GetByIdAsync(long id, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var node = await conn.QuerySingleOrDefaultAsync<FileNode>(
            "SELECT * FROM file_nodes WHERE id = @id", new { id });
        if (node == null) return null;

        node.Classification = (await conn.QuerySingleOrDefaultAsync<ClassificationRepository.Row>(
            ClassificationRepository.SelectSql + " WHERE file_node_id = @id", new { id }))?.Finish();
        node.Override = await conn.QuerySingleOrDefaultAsync<UserOverride>(
            "SELECT * FROM user_overrides WHERE file_node_id = @id", new { id });
        return node;
    }

    public async Task<IReadOnlyList<FileNode>> GetByDirectoryAsync(
        long jobId, string parentPath, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        // Step 1: load file nodes (plain, no ambiguous JOINs)
        System.Diagnostics.Debug.WriteLine($"[DB QUERY] GetByDirectoryAsync jobId={jobId} parentPath='{parentPath}'");
        var nodes = (await conn.QueryAsync<FileNode>(
            """SELECT * FROM file_nodes WHERE job_id = @jobId AND parent_path = @parentPath ORDER BY name""",
            new { jobId, parentPath })).AsList();
        System.Diagnostics.Debug.WriteLine($"[DB QUERY] → {nodes.Count} row(s) found");

        if (nodes.Count == 0) return nodes;

        // Step 2: load classifications for these files in one query
        // By a subquery, not by a list of ids: SQLite takes at most 32,766 parameters, and a folder can hold more files.
        const string inFolder = " WHERE file_node_id IN (SELECT id FROM file_nodes WHERE job_id = @jobId AND parent_path = @parentPath)";
        var classifications = (await conn.QueryAsync<ClassificationRepository.Row>(
            ClassificationRepository.SelectSql + inFolder,
            new { jobId, parentPath })).Select(r => r.Finish()).ToDictionary(c => c.FileNodeId);

        // Step 3: load user overrides
        var overrides = (await conn.QueryAsync<UserOverride>(
            "SELECT * FROM user_overrides" + inFolder,
            new { jobId, parentPath })).ToDictionary(u => u.FileNodeId);

        // Step 4: attach
        foreach (var node in nodes)
        {
            if (classifications.TryGetValue(node.Id, out var cls)) node.Classification = cls;
            if (overrides.TryGetValue(node.Id, out var uo)) node.Override = uo;
        }

        return nodes;
    }

    public async Task<IReadOnlyList<FileNode>> GetByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var nodes = new List<FileNode>(ids.Count);
        // In portions: every id is a parameter of the statement, and SQLite limits them.
        foreach (var part in ids.Distinct().Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var found = (await conn.QueryAsync<FileNode>("SELECT * FROM file_nodes WHERE id IN @part", new { part })).AsList();
            var classifications = (await conn.QueryAsync<ClassificationRepository.Row>(
                ClassificationRepository.SelectSql + " WHERE file_node_id IN @part",
                new { part })).Select(r => r.Finish()).ToDictionary(c => c.FileNodeId);
            var overrides = (await conn.QueryAsync<UserOverride>(
                "SELECT * FROM user_overrides WHERE file_node_id IN @part", new { part })).ToDictionary(u => u.FileNodeId);
            foreach (var node in found)
            {
                if (classifications.TryGetValue(node.Id, out var cls)) node.Classification = cls;
                if (overrides.TryGetValue(node.Id, out var uo)) node.Override = uo;
            }
            nodes.AddRange(found);
        }
        return nodes.OrderBy(n => n.FullPath, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<FileNode>> GetPendingAiAnalysisAsync(
        long jobId, int batchSize, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var nodes = await conn.QueryAsync<FileNode>(
            """
            SELECT * FROM file_nodes
            WHERE job_id = @jobId
              AND status = @status
            ORDER BY id
            LIMIT @batchSize
            """,
            new { jobId, status = (int)FileNodeStatus.Discovered, batchSize });

        return nodes.AsList();
    }

        public async Task<long> CountAiEligibleAsync(long jobId, CancellationToken ct = default)
        {
                await using var conn = _db.CreateConnection();
                await conn.OpenAsync(ct);
                return await conn.ExecuteScalarAsync<long>(
                        """
                        SELECT COUNT(*) FROM file_nodes
                        WHERE job_id = @jobId
                        """,
                        new { jobId });
        }

        public async Task<long> CountPendingAiAnalysisAsync(long jobId, CancellationToken ct = default)
        {
                await using var conn = _db.CreateConnection();
                await conn.OpenAsync(ct);
                return await conn.ExecuteScalarAsync<long>(
                        """
                        SELECT COUNT(*) FROM file_nodes
                        WHERE job_id = @jobId
                            AND status = @status
                        """,
                        new { jobId, status = (int)FileNodeStatus.Discovered });
        }

    public async Task UpdateMetadataAsync(FileNode node, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(
            """
            UPDATE file_nodes SET
                full_path = @FullPath,
                name = @Name,
                parent_path = @ParentPath,
                root_path = @RootPath,
                relative_path = @RelativePath,
                relative_dir = @RelativeDir,
                depth = @Depth,
                size = @Size,
                last_write_time = @LastWriteTime,
                extension = @Extension,
                file_type = @FileType,
                status = @Status,
                scanned_at = @ScannedAt,
                sensitive_markers = @SensitiveMarkers,
                sensitive_rule = @SensitiveRule,
                sensitive_rules_version = @SensitiveRulesVersion,
                scan_error_cause = @ScanErrorCause,
                scan_error = @ScanError
            WHERE id = @Id
            """,
            ToParameters(node));
    }

    public async Task<IReadOnlyList<FileNode>> GetBelowRulesVersionAsync(
        long jobId, int version, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var nodes = await conn.QueryAsync<FileNode>(new CommandDefinition(
            """
            SELECT * FROM file_nodes
            WHERE job_id = @jobId
              AND (sensitive_rules_version IS NULL OR sensitive_rules_version < @version)
            ORDER BY id
            """,
            new { jobId, version }, cancellationToken: ct));
        return nodes.AsList();
    }

    public async Task<IReadOnlyList<FileNode>> GetByTypeAsync(long jobId, Domain.Enums.FileType type, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var nodes = (await conn.QueryAsync<FileNode>(new CommandDefinition(
            "SELECT * FROM file_nodes WHERE job_id = @jobId AND file_type = @type ORDER BY id",
            new { jobId, type }, cancellationToken: ct))).AsList();
        // With the result: its markers count like those of the rules (SensitiveOutputGuard.GetMarkers).
        var classifications = (await conn.QueryAsync<ClassificationRepository.Row>(new CommandDefinition(
            ClassificationRepository.SelectSql + " WHERE file_node_id IN (SELECT id FROM file_nodes WHERE job_id = @jobId AND file_type = @type)",
            new { jobId, type }, cancellationToken: ct))).Select(r => r.Finish()).ToDictionary(c => c.FileNodeId);
        foreach (var node in nodes)
            if (classifications.TryGetValue(node.Id, out var cls)) node.Classification = cls;
        return nodes;
    }

    public async Task UpdateSensitiveAsync(IReadOnlyList<FileNode> nodes, CancellationToken ct = default)
    {
        if (nodes.Count == 0) return;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(
            """
            UPDATE file_nodes SET
                sensitive_markers = @SensitiveMarkers,
                sensitive_rule = @SensitiveRule,
                sensitive_rules_version = @SensitiveRulesVersion
            WHERE id = @Id
            """,
            nodes.Select(ToParameters), transaction: tx);
        await tx.CommitAsync(ct);
    }

    public async Task UpdateStatusAsync(long id, FileNodeStatus status, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(
            "UPDATE file_nodes SET status = @status WHERE id = @id",
            new { status = (int)status, id });
    }

    public async Task<long> CountByJobAsync(long jobId, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM file_nodes WHERE job_id = @jobId", new { jobId });
    }

    public async Task<IReadOnlyList<DirectoryFileInfo>> GetFileInfoForDirectoryAsync(
        long jobId, string parentPath, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var result = await conn.QueryAsync<DirectoryFileInfo>(
            """
            SELECT id, name, size, file_type, extension, last_write_time
            FROM file_nodes
            WHERE job_id = @jobId AND parent_path = @parentPath
            ORDER BY name
            """,
            new { jobId, parentPath });
        return result.AsList();
    }

    public async Task MarkAsSkippedAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await SetStatusAsync(conn, ids, FileNodeStatus.Discovered, FileNodeStatus.Skipped, ct);
    }

    /// <summary>In portions (a statement takes a limited number of parameters) and in one transaction.</summary>
    private static async Task SetStatusAsync(Microsoft.Data.Sqlite.SqliteConnection conn, IReadOnlyList<long> ids,
        FileNodeStatus from, FileNodeStatus to, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var part in ids.Chunk(500))
            await conn.ExecuteAsync(new CommandDefinition("UPDATE file_nodes SET status = @to WHERE id IN @part AND status = @from",
                new { to = (int)to, from = (int)from, part }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task ResetReviewStatusAsync(long id, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE file_nodes SET status = CASE
                WHEN EXISTS (SELECT 1 FROM ai_results a WHERE a.file_node_id = file_nodes.id AND a.error IS NOT NULL) THEN @error
                WHEN EXISTS (SELECT 1 FROM ai_results a WHERE a.file_node_id = file_nodes.id) THEN @analyzed
                WHEN analysis_skip IS NOT NULL THEN @skipped
                WHEN EXISTS (
                    SELECT 1 FROM directory_nodes d
                    LEFT JOIN directory_verdicts v ON v.directory_node_id = d.id
                    LEFT JOIN directory_overrides dov ON dov.directory_node_id = d.id
                    WHERE d.job_id = file_nodes.job_id AND d.full_path = file_nodes.parent_path
                      AND COALESCE(dov.verdict, v.verdict) IN ('unit', 'system')) THEN @skipped
                ELSE @discovered END
            WHERE id = @id
            """,
            new
            {
                id,
                error = (int)FileNodeStatus.Error,
                analyzed = (int)FileNodeStatus.AiAnalyzed,
                skipped = (int)FileNodeStatus.Skipped,
                discovered = (int)FileNodeStatus.Discovered
            }, cancellationToken: ct));
    }

    public async Task MarkAsProcessingAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await SetStatusAsync(conn, ids, FileNodeStatus.Discovered, FileNodeStatus.Processing, ct);
    }

    public async Task ResetStaleProcessingAsync(long jobId, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(
            "UPDATE file_nodes SET status = @discovered WHERE job_id = @jobId AND status = @processing",
            new
            {
                discovered = (int)FileNodeStatus.Discovered,
                jobId,
                processing = (int)FileNodeStatus.Processing
            });
    }

    public async Task<int> ReleaseFailedAsync(long jobId, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await conn.ExecuteAsync(
            """
            UPDATE file_nodes SET status = @discovered
            WHERE job_id = @jobId AND status = @error
              AND id NOT IN (SELECT file_node_id FROM user_overrides)
            """,
            new
            {
                discovered = (int)FileNodeStatus.Discovered,
                jobId,
                error = (int)FileNodeStatus.Error
            });
    }

    public async Task<int> ReleaseStaleSkippedAsync(long jobId, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE file_nodes SET status = @discovered
            WHERE job_id = @jobId AND status = @skipped AND analysis_skip IS NULL
              AND id NOT IN (SELECT file_node_id FROM ai_results)
              AND EXISTS (
                  SELECT 1 FROM directory_nodes d
                  LEFT JOIN directory_verdicts v ON v.directory_node_id = d.id
                  LEFT JOIN directory_overrides dov ON dov.directory_node_id = d.id
                  WHERE d.job_id = file_nodes.job_id AND d.full_path = file_nodes.parent_path
                    AND COALESCE(dov.verdict, v.verdict) NOT IN ('unit', 'system'))
            """,
            new
            {
                discovered = (int)FileNodeStatus.Discovered,
                jobId,
                skipped = (int)FileNodeStatus.Skipped
            }, cancellationToken: ct));
    }

    /// <summary>
    /// Parameter object for inserts and updates. Dapper would bind <see cref="SensitiveMarker"/>
    /// as its integer value; the column holds the fixed token list instead.
    /// </summary>
    private static object ToParameters(FileNode n) => new
    {
        n.Id,
        n.JobId,
        n.FullPath,
        n.Name,
        n.ParentPath,
        n.RootPath,
        n.RelativePath,
        n.RelativeDir,
        n.Depth,
        n.Size,
        n.LastWriteTime,
        n.Extension,
        n.FileType,
        n.Status,
        n.ScannedAt,
        SensitiveMarkers = SensitiveMarkerNames.Format(n.SensitiveMarkers),
        n.SensitiveRule,
        n.SensitiveRulesVersion,
        n.ScanErrorCause,
        n.ScanError
    };

    public async Task InsertLinksAsync(IEnumerable<FileLinkNode> links, CancellationToken ct = default)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(
            """
            INSERT OR IGNORE INTO file_links (job_id, full_path, name, parent_path, link_kind, link_target, scanned_at)
            VALUES (@JobId, @FullPath, @Name, @ParentPath, @LinkKind, @LinkTarget, @ScannedAt)
            """,
            links, transaction: tx);
        await tx.CommitAsync(ct);
    }
}
