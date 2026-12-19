using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFileOrganizer.Infrastructure.Persistence;
using SmartFileOrganizer.Infrastructure.Persistence.Migrations;

namespace SmartFileOrganizer.Application.Tests;

/// <summary>
/// Schema migrations against real SQLite files in a temp directory.
/// </summary>
public class SchemaMigrationTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;

    public SchemaMigrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"sfo_migr_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "data.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False;");
        conn.Open();
        return conn;
    }

    private static Task<long> CountTable(SqliteConnection conn, string name) =>
        conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name", new { name });

    /// <summary>Recreates a database as the app created it before numbered migrations:
    /// all step-1 tables, an empty db_version table, and some user data.</summary>
    private async Task CreateLegacyDatabaseAsync()
    {
        await using var conn = Open();
        await using (var tx = conn.BeginTransaction())
        {
            await SchemaMigrator.BuiltIn[0].ApplyAsync(conn, tx, CancellationToken.None);
            tx.Commit();
        }

        await conn.ExecuteAsync(
            "INSERT INTO scan_jobs (root_path, status, created_at) VALUES ('/legacy', 3, '2026-01-01T00:00:00Z')");
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM db_version"));
    }

    [Fact]
    public void BuiltIn_StartsWithInitialSchema_AndIsContiguous()
    {
        var migrator = new SchemaMigrator(SchemaMigrator.BuiltIn, NullLogger.Instance);

        Assert.Equal(1, migrator.Migrations[0].Version);
        Assert.Equal(Enumerable.Range(1, migrator.Migrations.Count), migrator.Migrations.Select(m => m.Version));
        Assert.Equal(migrator.Migrations.Count, migrator.LatestVersion);
    }

    [Fact]
    public async Task EmptyDatabase_IsMigratedToLatest_WithOneVersionRowPerStep()
    {
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);

        var version = await db.InitializeAsync();

        var latest = SchemaMigrator.BuiltIn.Count;
        Assert.Equal(latest, version);

        await using var conn = Open();
        var recorded = (await conn.QueryAsync<int>("SELECT version FROM db_version ORDER BY version")).ToList();
        Assert.Equal(Enumerable.Range(1, latest), recorded);

        foreach (var table in new[] { "scan_jobs", "directory_nodes", "file_nodes", "ai_results",
                                      "user_overrides", "ai_directory_results", "directory_verdicts" })
        {
            Assert.Equal(1, await CountTable(conn, table));
        }
    }

    [Fact]
    public async Task SecondInitialize_IsNoOp()
    {
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        var first = await db.InitializeAsync();
        var second = await db.InitializeAsync();

        Assert.Equal(first, second);
        await using var conn = Open();
        Assert.Equal(first, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM db_version"));
    }

    [Fact]
    public async Task LegacyDatabaseWithoutVersionRow_IsTreatedAsVersion1_AndKeepsData()
    {
        await CreateLegacyDatabaseAsync();

        var version = await new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance).InitializeAsync();

        Assert.Equal(SchemaMigrator.BuiltIn.Count, version);
        await using var conn = Open();
        Assert.Equal(1, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM db_version WHERE version = 1"));
        Assert.Equal("/legacy", await conn.ExecuteScalarAsync<string>("SELECT root_path FROM scan_jobs"));
    }

    [Fact]
    public async Task LegacyDatabase_GetsLaterStepsApplied()
    {
        await CreateLegacyDatabaseAsync();
        var steps = SchemaMigrator.BuiltIn.Append(new AddNoteColumnStep(SchemaMigrator.BuiltIn.Count + 1));
        var migrator = new SchemaMigrator(steps, NullLogger.Instance);

        await using var conn = Open();
        var version = await migrator.MigrateAsync(conn);

        Assert.Equal(migrator.LatestVersion, version);
        var columns = (await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('scan_jobs')")).ToList();
        Assert.Contains("test_note", columns);
        Assert.Equal("/legacy", await conn.ExecuteScalarAsync<string>("SELECT root_path FROM scan_jobs"));
    }

    [Fact]
    public async Task FailingStep_IsRolledBack_AndVersionStaysAtPreviousStep()
    {
        var before = SchemaMigrator.BuiltIn.Count;
        var steps = SchemaMigrator.BuiltIn.Append(new FailingStep(before + 1));
        var migrator = new SchemaMigrator(steps, NullLogger.Instance);

        await using var conn = Open();
        await Assert.ThrowsAsync<InvalidOperationException>(() => migrator.MigrateAsync(conn));

        Assert.Equal(before, await SchemaMigrator.GetCurrentVersionAsync(conn));
        Assert.Equal(0, await CountTable(conn, "half_done"));
    }

    [Fact]
    public async Task DatabaseNewerThanBuild_IsRefused()
    {
        await new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance).InitializeAsync();
        await using (var conn = Open())
        {
            await conn.ExecuteAsync(
                "INSERT INTO db_version (version, applied_at) VALUES (999, '2026-01-01T00:00:00Z')");
        }

        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.InitializeAsync());
        Assert.Contains("999", ex.Message);
    }

    /// <summary>
    /// The step of the verdict <c>dump</c> rebuilds <c>directory_verdicts</c> so that the CHECK constraint allows
    /// it; rows stored before keep their id and values.
    /// </summary>
    [Fact]
    public async Task DumpVerdictStep_AllowsTheVerdictDump_AndKeepsExistingVerdicts()
    {
        var step = SchemaMigrator.BuiltIn.Single(m => m.Description == "Directory verdict dump").Version;
        await using var conn = Open();
        await new SchemaMigrator(SchemaMigrator.BuiltIn.Where(m => m.Version < step), NullLogger.Instance).MigrateAsync(conn);
        await conn.ExecuteAsync("""
            INSERT INTO scan_jobs (root_path, status, created_at) VALUES ('/old', 3, '2026-11-12T00:00:00Z');
            INSERT INTO directory_nodes (job_id, full_path, name, parent_path, root_path, relative_path, scanned_at)
            VALUES (1, '/old/Handy', 'Handy', '/old', '/old', 'Handy', '2026-11-12T00:00:00Z'),
                   (1, '/old/Profil', 'Profil', '/old', '/old', 'Profil', '2026-11-12T00:00:00Z');
            INSERT INTO directory_verdicts (directory_node_id, verdict, source, rule, retention, reason, unit_directory_node_id, profile_json, judged_at)
            VALUES (1, 'unit', 'rule', 'dump', 'review', 'Recognised as a phone dump', 1, '{}', '2026-11-12T00:00:00Z');
            """);
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync("""
            INSERT INTO directory_verdicts (directory_node_id, verdict, source, profile_json, judged_at)
            VALUES (2, 'dump', 'rule', '{}', '2026-11-12T00:00:00Z')
            """));

        await new SchemaMigrator(SchemaMigrator.BuiltIn, NullLogger.Instance).MigrateAsync(conn);

        var kept = await conn.QuerySingleAsync<(long Id, string Verdict, string Rule, long Unit)>(
            "SELECT id, verdict, rule, unit_directory_node_id FROM directory_verdicts WHERE directory_node_id = 1");
        Assert.Equal((1L, "unit", "dump", 1L), kept);
        await conn.ExecuteAsync("""
            INSERT INTO directory_verdicts (directory_node_id, verdict, source, rule, profile_json, judged_at)
            VALUES (2, 'dump', 'rule', 'dump', '{}', '2026-11-12T00:00:00Z')
            """);
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync(
            "UPDATE directory_verdicts SET verdict = 'abzug' WHERE directory_node_id = 2"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_dir_verdicts_unit'"));
    }

    /// <summary>
    /// The step of the kind <c>discard</c> rebuilds <c>plan_actions</c>; actions stored before keep their id and values,
    /// and the journal steps that point at them stay (https://github.com/crack666/smart_file_organizer/issues/105).
    /// </summary>
    [Fact]
    public async Task DiscardKindStep_AllowsDiscard_AndKeepsActionsAndTheirJournal()
    {
        var step = SchemaMigrator.BuiltIn.Single(m => m.Description == "Plan action kind discard").Version;
        await using var conn = Open();
        await new SchemaMigrator(SchemaMigrator.BuiltIn.Where(m => m.Version < step), NullLogger.Instance).MigrateAsync(conn);
        await conn.ExecuteAsync("""
            INSERT INTO scan_jobs (root_path, status, created_at) VALUES ('/old', 3, '2026-11-14T00:00:00Z');
            INSERT INTO plans (job_id, created_at, libraries, notes) VALUES (1, '2026-11-14T00:00:00Z', '[]', '[]');
            INSERT INTO plan_actions (plan_id, finding_key, finding_kind, unit, source_kind, source_path, relative_path,
                files, bytes, kind, recommended, reason, origin, state, updated_at)
            VALUES (1, 'k1', 'in_noise', 'u', 'file', '/old/a.tmp', 'a.tmp', 1, 5, 'quarantine', 'move', 'r', 'human', 'executed',
                    '2026-11-14T00:00:00Z');
            INSERT INTO plan_steps (plan_id, action_id, kind, state, source_path, hold_path, bytes, hash, started_at)
            VALUES (1, 1, 'hold', 'done', '/old/a.tmp', '/old/.sfo-hold/a.tmp', 5, 'abc', '2026-11-14T00:00:00Z');
            """);
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync("UPDATE plan_actions SET kind = 'discard' WHERE id = 1"));

        await new SchemaMigrator(SchemaMigrator.BuiltIn, NullLogger.Instance).MigrateAsync(conn);

        var kept = await conn.QuerySingleAsync<(long Id, string Kind, string State)>("SELECT id, kind, state FROM plan_actions");
        Assert.Equal((1L, "quarantine", "executed"), kept);
        Assert.Equal(1, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM plan_steps WHERE action_id = 1"));
        await conn.ExecuteAsync("UPDATE plan_actions SET kind = 'discard', recommended = 'discard' WHERE id = 1");
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync("UPDATE plan_actions SET kind = 'trash' WHERE id = 1"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_plan_actions_plan'"));
        // The journal still points at the rebuilt table: removing the plan takes its actions and steps along.
        await conn.ExecuteAsync("PRAGMA foreign_keys=ON; DELETE FROM plans WHERE id = 1;");
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM plan_steps"));
    }

    /// <summary>
    /// The step of <c>sfo plan add</c> rebuilds <c>plan_actions</c> for actions without a finding; stored actions and their
    /// journal stay (https://github.com/crack666/smart_file_organizer/issues/136).
    /// </summary>
    [Fact]
    public async Task AddedActionsStep_AllowsNoFinding_AndKeepsActionsAndTheirJournal()
    {
        var step = SchemaMigrator.BuiltIn.Single(m => m.Description == "Plan actions without a finding").Version;
        await using var conn = Open();
        await new SchemaMigrator(SchemaMigrator.BuiltIn.Where(m => m.Version < step), NullLogger.Instance).MigrateAsync(conn);
        await conn.ExecuteAsync("""
            INSERT INTO scan_jobs (root_path, status, created_at) VALUES ('/old', 3, '2026-12-01T00:00:00Z');
            INSERT INTO plans (job_id, created_at, libraries, notes) VALUES (1, '2026-12-01T00:00:00Z', '[]', '[]');
            INSERT INTO plan_actions (plan_id, finding_key, finding_kind, unit, source_kind, source_path, relative_path,
                files, bytes, kind, recommended, reason, note, origin, state, sensitive, decided_by, updated_at)
            VALUES (1, 'k1', 'duplicate', 'u', 'file', '/old/a.tmp', 'a.tmp', 1, 5, 'discard', 'move', 'r', 'n', 'human', 'executed', 1,
                    'human', '2026-12-01T00:00:00Z');
            INSERT INTO plan_steps (plan_id, action_id, kind, state, source_path, hold_path, bytes, hash, started_at)
            VALUES (1, 1, 'hold', 'done', '/old/a.tmp', '/old/.sfo-hold/a.tmp', 5, 'abc', '2026-12-01T00:00:00Z');
            """);
        const string all = "SELECT group_concat(quote(id) || quote(finding_key) || quote(finding_kind) || quote(kind) || quote(recommended) "
                           + "|| quote(note) || quote(state) || quote(sensitive) || quote(decided_by) || quote(updated_at)) FROM plan_actions";
        var before = await conn.ExecuteScalarAsync<string>(all);

        await new SchemaMigrator(SchemaMigrator.BuiltIn, NullLogger.Instance).MigrateAsync(conn);

        Assert.Equal(before, await conn.ExecuteScalarAsync<string>(all));
        Assert.Equal(1, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM plan_steps WHERE action_id = 1"));
        await conn.ExecuteAsync("UPDATE plan_actions SET finding_kind = 'none' WHERE id = 1");
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync("UPDATE plan_actions SET finding_kind = 'other' WHERE id = 1"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM pragma_foreign_key_check"));
    }

    [Fact]
    public void DuplicateVersions_AreRejected()
    {
        var steps = SchemaMigrator.BuiltIn.Append(new AddNoteColumnStep(1));
        var ex = Assert.Throws<InvalidOperationException>(() => new SchemaMigrator(steps, NullLogger.Instance));
        Assert.Contains("Duplicate", ex.Message);
    }

    [Fact]
    public void GapInVersions_IsRejected()
    {
        var steps = SchemaMigrator.BuiltIn.Append(new AddNoteColumnStep(SchemaMigrator.BuiltIn.Count + 2));
        Assert.Throws<InvalidOperationException>(() => new SchemaMigrator(steps, NullLogger.Instance));
    }

    private sealed class AddNoteColumnStep(int version) : SqlSchemaMigration
    {
        public override int Version => version;
        public override string Description => "test: add scan_jobs.test_note";
        protected override string Sql => "ALTER TABLE scan_jobs ADD COLUMN test_note TEXT;";
    }

    private sealed class FailingStep(int version) : ISchemaMigration
    {
        public int Version => version;
        public string Description => "test: create a table, then fail";

        public async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
        {
            await connection.ExecuteAsync("CREATE TABLE half_done (id INTEGER)", transaction: transaction);
            throw new InvalidOperationException("simulated failure");
        }
    }
}
