using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFileOrganizer.Cli.Contract;
using SmartFileOrganizer.Infrastructure.Persistence;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// The output says where files end up in one way, whoever decided it, and as the plan then does it
/// (https://github.com/crack666/smart_file_organizer/issues/137).
/// </summary>
public partial class FindingTargetsCommandTests
{
    private const string Camping = "Zelten am See 2019";

    [Fact]
    public async Task AFolderThatMovesWhole_HasOneDestination_WhoeverDecided_AndThePlanUsesIt()
    {
        Photos(_source, Camping, new DateTime(2019, 8, 3, 10, 0, 0), 4, "src");
        var (library, source) = await PrepareAsync();
        await JudgeAsync(source, Camping, "uniform");
        var job = source.ToString();
        var places = Places();

        // The rules: a subfolder that does not exist yet is a new folder, also inside an existing one.
        var byRule = await CampingTargetAsync(job);
        Assert.Equal(("new_folder", "Fotos/" + Camping, "Fotos/" + Camping),
            (Str(byRule, "status"), Str(byRule, "relative_path"), Str(byRule, "destination_relative")));
        var key = Str(byRule, "key");

        // A match stored before this was told apart is corrected without a new match.
        await ExecuteAsync("UPDATE finding_targets SET status = 'existing_folder' WHERE finding_key = @key", new { key });
        var reused = await CampingTargetAsync(job);
        Assert.Equal(("new_folder", true), (Str(reused, "status"), reused.GetProperty("reused").GetBoolean()));

        var candidates = await OkAsync("findings", "candidates", job);
        var camping = Candidate(candidates, key);
        Assert.Equal((Camping, true), (Str(camping, "unit_name"), camping.GetProperty("keep_whole").GetBoolean()));
        // Loose files have no name of their own.
        var loose = candidates.GetProperty("items").EnumerateArray().Single(i => Str(i, "relative_path") == "Neuer Ordner");
        Assert.Equal((JsonValueKind.Null, false), (loose.GetProperty("unit_name").ValueKind, loose.GetProperty("keep_whole").GetBoolean()));

        // The controller names the folder it goes into; the destination is the same.
        var placed = (await OkAsync(places, "findings", "place", job, key, "--status", "existing_folder", "--folder", "Fotos", "--reason", "An occasion."))
            .GetProperty("items")[0];
        Assert.Equal(("Fotos", "Fotos/" + Camping), (Str(placed, "relative_path"), Str(placed, "destination_relative")));
        Assert.Empty(placed.GetProperty("creates").EnumerateArray());
        Assert.Equal("Fotos/" + Camping, Str(await CampingTargetAsync(job), "destination_relative"));
        Assert.Equal("Fotos/" + Camping,
            Str(Candidate(await OkAsync("findings", "candidates", job), key).GetProperty("stored"), "destination_relative"));

        var action = Assert.Single(await PlannedAsync(job, key));
        Assert.Equal(("folder", Path.Combine(_library, "Fotos", Camping)), (Str(action, "source_kind"), Str(action, "target")));
        Assert.Equal(library, action.GetProperty("library_job_id").GetInt64());
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("uniform")]
    public async Task AFolderOfWhichOnlySomeFilesGo_IsNotKeptWhole_AndItsFilesLieWhereTheTargetSays(string verdict)
    {
        Photos(_source, Camping, new DateTime(2019, 8, 3, 10, 0, 0), 4, "src");
        // The library holds two of the four already.
        Directory.CreateDirectory(Path.Combine(_library, "Alt"));
        foreach (var file in Directory.GetFiles(Path.Combine(_source, Camping)).Order(StringComparer.Ordinal).Take(2))
            File.Copy(file, Path.Combine(_library, "Alt", Path.GetFileName(file)));
        var (_, source) = await PrepareAsync();
        await JudgeAsync(source, Camping, verdict);
        var job = source.ToString();

        var item = (await OkAsync("findings", "candidates", job)).GetProperty("items").EnumerateArray().Single(i => Str(i, "relative_path") == Camping);
        Assert.Equal((Camping, false, 2L),
            (Str(item, "unit_name"), item.GetProperty("keep_whole").GetBoolean(), item.GetProperty("files").GetInt64()));

        var key = Str(item, "key");
        var placed = (await OkAsync(Places(), "findings", "place", job, key, "--status", "existing_folder", "--folder", "Fotos", "--reason", "An occasion."))
            .GetProperty("items")[0];
        Assert.Equal("Fotos", Str(placed, "destination_relative"));
        var actions = await PlannedAsync(job, key);
        Assert.Equal(2, actions.Count);
        Assert.All(actions, a => Assert.Equal(("file", Path.Combine(_library, "Fotos")), (Str(a, "source_kind"), Path.GetDirectoryName(Str(a, "target")))));
    }

    [Fact]
    public async Task ANewFolder_MayLieInFoldersThatAreNewToo_AsInPlanImport()
    {
        var (_, source) = await PrepareAsync();
        var job = source.ToString();
        var places = Places();
        var key = Str(PhotoBrief(await OkAsync("findings", job, "--summary")), "key");

        File.WriteAllText(Path.Combine(_library, "Fotos", "2014"), "a file, no folder");
        var (exit, refused) = await RunAsync(places, "findings", "place", job, key, "--status", "new_folder", "--folder", "Fotos/2014/Skikurs", "--reason", "test");
        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal("invalid_path", refused.GetProperty("result").GetProperty("refused")[0].GetProperty("problems")[0].GetString());

        var placed = (await OkAsync(places, "findings", "place", job, key, "--status", "new_folder", "--folder", "Fotos/2015/Skikurs", "--reason", "Year and occasion."))
            .GetProperty("items")[0];
        Assert.Equal(["Fotos/2015", "Fotos/2015/Skikurs"], placed.GetProperty("creates").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("Fotos/2015/Skikurs", Str(placed, "destination_relative"));

        await OkAsync(places, "findings", "accept", job, key);
        var plan = (await OkAsync(places, "plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        var actions = (await OkAsync(places, "plan", "show", plan)).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(4, actions.Count);
        var target = Path.Combine(_library, "Fotos", "2015", "Skikurs");
        Assert.All(actions, a => Assert.Equal(target, Path.GetDirectoryName(Str(a, "target"))));

        // plan import takes two new levels as well.
        var file = Path.Combine(_dir, "changes.json");
        var other = Path.Combine(_library, "Fotos", "2016", "Skikurs", "a.jpg");
        File.WriteAllText(file, JsonSerializer.Serialize(new { actions = new[] { new { id = actions[0].GetProperty("id").GetInt64(), target = other } } }));
        await OkAsync(places, "plan", "import", plan, file);

        await OkAsync(places, "plan", "approve", plan, "--all");
        await OkAsync(places, "plan", "apply", plan, "--execute");
        Assert.True(File.Exists(other));
        Assert.Equal(3, Directory.GetFiles(target).Length);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<JsonElement> CampingTargetAsync(string job) =>
        (await OkAsync("findings", "targets", job)).GetProperty("items").EnumerateArray()
        .Single(i => Str(i, "title").Contains(Camping, StringComparison.Ordinal));

    /// <summary>The actions of a new plan for one accepted finding.</summary>
    private async Task<List<JsonElement>> PlannedAsync(string job, string key)
    {
        await OkAsync("findings", "accept", job, key);
        var plan = (await OkAsync(Places(), "plan", "create", job)).GetProperty("plan_id").GetInt64().ToString();
        return (await OkAsync(Places(), "plan", "show", plan)).GetProperty("items").EnumerateArray().ToList();
    }

    private async Task<int> ExecuteAsync(string sql, object args)
    {
        await using var conn = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance).CreateConnection();
        await conn.OpenAsync();
        return await conn.ExecuteAsync(sql, args);
    }

    /// <summary>Stores the judgement of a source folder as the analysis would.</summary>
    private async Task JudgeAsync(long job, string folder, string verdict) => Assert.Equal(1, await ExecuteAsync("""
        INSERT INTO directory_verdicts (directory_node_id, verdict, source, profile_json, judged_at)
        SELECT id, @verdict, 'rule', '{}', '2026-12-19T00:00:00Z' FROM directory_nodes WHERE job_id = @job AND full_path = @path
        """, new { job, verdict, path = Path.Combine(_source, folder) }));
}
