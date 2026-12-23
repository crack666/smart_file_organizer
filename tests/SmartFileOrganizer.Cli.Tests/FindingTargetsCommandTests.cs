using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFileOrganizer.Cli.Contract;
using SmartFileOrganizer.Domain.Enums;
using SmartFileOrganizer.Domain.Interfaces;
using SmartFileOrganizer.Domain.Models;
using SmartFileOrganizer.Infrastructure.Persistence;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// <c>sfo findings targets</c> (https://github.com/crack666/smart_file_organizer/issues/83): the match of
/// <c>sfo library match</c> for every finding that should move, stored per finding, shown by the findings and taken over
/// by the plan. A generated library and source with invented names in a temp folder; the source files carry descriptions
/// as the analysis would store them, library folders are described by a scripted model and a scripted judge compares the
/// descriptions. No real model.
/// </summary>
public partial class FindingTargetsCommandTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;
    private readonly string _library;
    private readonly string _source;

    public FindingTargetsCommandTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"sfo_ftargets_{Guid.NewGuid():N}");
        _dbPath = Path.Combine(_dir, "state", "data.db");
        _library = Path.Combine(_dir, "ablage");
        _source = Path.Combine(_dir, "fund");

        Photos(_library, "Fotos/Skifahrt 2015", new DateTime(2015, 2, 7, 10, 0, 0), 5, "lib");
        Photos(_library, "Fotos/Grillen 2016", new DateTime(2016, 7, 16, 18, 0, 0), 4, "lib");
        for (var m = 1; m <= 3; m++)
            Write(_library, $"Dokumente/Rechnungen Stadtwerke/rechnung_2023_0{m}.pdf", $"Stadtwerke {m}", new DateTime(2023, m, 10));

        // The source: loose ski photos in a folder without a meaningful name, nowhere in the library yet.
        Photos(_source, "Neuer Ordner", new DateTime(2015, 2, 8, 9, 0, 0), 4, "src");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Photos(string root, string folder, DateTime start, int count, string salt)
    {
        for (var i = 0; i < count; i++)
        {
            var time = start.AddMinutes(30 * i);
            Write(root, $"{folder}/IMG_{time:yyyyMMdd_HHmmss}.jpg", $"{salt} {folder} {i}", time);
        }
    }

    private static void Write(string root, string relative, string content, DateTime time)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTime(path, time);
    }

    // ------------------------------------------------------------------ the scripted model

    private static FileFact F(FileFactKey key, string value) => new(key, value, FactSource.Model);

    private static readonly FileFact[] Ski =
    [
        F(FileFactKey.Occasion, "holiday"), F(FileFactKey.Scene, "snowy slope"), F(FileFactKey.Activity, "skiing"),
        F(FileFactKey.Setting, "outdoor"), F(FileFactKey.Season, "winter")
    ];

    private static IReadOnlyList<FileFact> LibraryFacts(string relativePath) => relativePath switch
    {
        _ when relativePath.Contains("Skifahrt", StringComparison.Ordinal) => Ski,
        // The loose photos of the source, when the match describes them itself (Issue 85).
        _ when relativePath.StartsWith("Neuer Ordner/", StringComparison.Ordinal) => Ski,
        _ when relativePath.Contains("Grillen", StringComparison.Ordinal) =>
            [F(FileFactKey.Occasion, "celebration"), F(FileFactKey.Scene, "garden grill"), F(FileFactKey.Season, "summer")],
        _ when relativePath.Contains("Stadtwerke", StringComparison.Ordinal) =>
            [F(FileFactKey.DocumentKind, "invoice"), F(FileFactKey.Issuer, "Stadtwerke Musterstadt")],
        _ => []
    };

    /// <summary>Stores description facts for the source photos as <c>sfo analyze</c> would.</summary>
    private async Task DescribeSourceAsync(long job)
    {
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        var facts = new FileFactRepository(db);
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        var ids = await conn.QueryAsync<long>("SELECT id FROM file_nodes WHERE job_id = @job", new { job });
        foreach (var id in ids)
            await facts.ReplaceAsync(id, Ski);
    }

    private sealed class DescribingOllama : IOllamaService
    {
        public ConcurrentBag<string> Described { get; } = [];

        /// <summary>The marker the model gives a file it is asked about.</summary>
        public Func<string, SensitiveMarker> Marks { get; init; } = _ => SensitiveMarker.None;

        public Task<FileClassification> ClassifyAsync(OllamaClassificationInput input, CancellationToken ct = default)
        {
            Described.Add(input.File.RelativePath.Replace('\\', '/'));
            return Task.FromResult(new FileClassification
            {
                FileNodeId = input.File.Id,
                Category = FileCategory.Photo,
                ModelUsed = "scripted",
                AnalyzedAt = DateTime.UtcNow,
                IsAiResult = true,
                SensitiveMarkers = Marks(input.File.RelativePath.Replace('\\', '/')),
                DescribedFacts = LibraryFacts(input.File.RelativePath.Replace('\\', '/')).ToList()
            });
        }

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<OllamaLocalModel>> GetLocalModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OllamaLocalModel>>([]);
        public Task WarmModelAsync(string? model = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<DirectoryPreAssessmentOutcome> PreAssessDirectoryAsync(DirectoryPreAssessmentInput input, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DirectoryClassificationResult> SummarizeDirectoryAsync(DirectorySummaryInput input, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoReadPreparer : IClassificationInputPreparer
    {
        public Task<OllamaClassificationInput> PrepareAsync(FileNode file, CancellationToken ct = default) =>
            Task.FromResult(new OllamaClassificationInput { File = file });
    }

    /// <summary>The same occasion fits, another one contradicts; names of new folders are scripted.</summary>
    private sealed partial class JudgingAdvisor : ILibraryAdvisor
    {
        public ConcurrentQueue<LibraryAdviceRequest> Requests { get; } = new();

        public Task<LibraryAdviceReply> AskAsync(LibraryAdviceRequest request, CancellationToken ct = default)
        {
            Requests.Enqueue(request);
            if (request.Task != LibraryAdviceTask.Fit)
                return Task.FromResult(new LibraryAdviceReply("""{ "name": "Ausflug 2015", "reason": "scripted" }""", "scripted", null, null));
            var lines = request.Facts.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var unit = Occasion(lines[0]);
            var verdicts = lines.Where(l => CandidateRegex().IsMatch(l)).Select(l =>
            {
                var fit = Occasion(l) == unit ? "fits" : "contradicts";
                return new
                {
                    id = l[..l.IndexOf(' ')], fit, shared = fit == "fits" ? $"the {unit} on the snowy slope" : "",
                    shared_kind = fit == "fits" ? "occasion" : "none", reason = fit == "fits" ? $"both show {unit}" : "another occasion"
                };
            });
            var content = JsonSerializer.Serialize(new { verdicts });
            return Task.FromResult(new LibraryAdviceReply(content, "scripted-judge", content, null));
        }

        private static string Occasion(string line) => OccasionRegex().Match(line).Groups[1].Value;

        [GeneratedRegex(@"^c\d+ \|")]
        private static partial Regex CandidateRegex();

        [GeneratedRegex(@"occasion: ([a-z]+) ")]
        private static partial Regex OccasionRegex();
    }

    private (Action<IServiceCollection> Configure, DescribingOllama Model, JudgingAdvisor Judge) WithModel(
        Func<string, SensitiveMarker>? marks = null)
    {
        var model = new DescribingOllama { Marks = marks ?? (_ => SensitiveMarker.None) };
        var judge = new JudgingAdvisor();
        return (services =>
        {
            services.AddSingleton<IOllamaService>(model);
            services.AddSingleton<IClassificationInputPreparer>(new NoReadPreparer());
            services.AddSingleton<ILibraryAdvisor>(judge);
        }, model, judge);
    }

    // ------------------------------------------------------------------ helpers

    private sealed class FixedPlaces(params string[] places) : IProtectedPlaces
    {
        public IReadOnlyList<string> Get() => places;
    }

    private async Task<JsonElement> OkAsync(Action<IServiceCollection>? configure, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await SfoApp.RunAsync([.. args, "--json", "--db", _dbPath],
            new CliHost { Out = stdout, Error = stderr, ConfigureServices = configure });
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.True(exit == ExitCodes.Ok, doc.RootElement + stderr.ToString());
        return doc.RootElement.GetProperty("result").Clone();
    }

    private Task<JsonElement> OkAsync(params string[] args) => OkAsync(null, args);

    private async Task<(int Exit, JsonElement Doc)> RunAsync(Action<IServiceCollection>? configure, params string[] args)
    {
        var stdout = new StringWriter();
        var exit = await SfoApp.RunAsync([.. args, "--json", "--db", _dbPath],
            new CliHost { Out = stdout, Error = new StringWriter(), ConfigureServices = configure });
        using var doc = JsonDocument.Parse(stdout.ToString());
        return (exit, doc.RootElement.Clone());
    }

    private async Task<(long Library, long Source)> PrepareAsync()
    {
        var library = (await OkAsync("scan", _library, "--role", "library", "--structure-only")).GetProperty("job").GetProperty("id").GetInt64();
        var source = (await OkAsync("scan", _source, "--role", "source")).GetProperty("job").GetProperty("id").GetInt64();
        await OkAsync("compare", source.ToString(), "--against", library.ToString());
        await OkAsync("bundles", "build", source.ToString());
        await DescribeSourceAsync(source);
        return (library, source);
    }

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    /// <summary>The not_backed_up finding about the loose photos.</summary>
    private static JsonElement PhotoBrief(JsonElement summary) =>
        summary.GetProperty("top").EnumerateArray().Single(b => Str(b, "kind") == "not_backed_up" && Str(b, "relative_path") == "Neuer Ordner");

    // ------------------------------------------------------------------ done when

    /// <summary>
    /// After the target match the summary names the ski trip folder for the loose ski photos, with the reason, and the plan
    /// makes a move into that folder out of it. Before, the finding stood without a target and the plan could only leave it.
    /// </summary>
    [Fact]
    public async Task AfterTheMatch_TheSummaryNamesTheTarget_AndThePlanMovesThere()
    {
        var (library, source) = await PrepareAsync();
        var job = source.ToString();

        var before = await OkAsync("findings", job, "--summary");
        var brief = PhotoBrief(before);
        Assert.Equal(JsonValueKind.Null, brief.GetProperty("target").ValueKind);
        Assert.Equal("not_matched", Str(brief, "target_status"));
        Assert.Equal(1, before.GetProperty("storage").GetProperty("unplaced_by_reason").GetProperty("not_matched").GetInt32());
        Assert.Contains($"sfo findings targets {job}", before.GetProperty("missing_steps").EnumerateArray().Select(s => s.GetString()));

        var (configure, _, _) = WithModel();
        var run = await OkAsync(configure, "findings", "targets", job, "--local-model");
        var item = run.GetProperty("items").EnumerateArray().Single(i => Str(i, "key") == Str(brief, "key"));
        Assert.Equal("existing_folder", Str(item, "status"));
        Assert.Equal("Fotos/Skifahrt 2015", Str(item, "relative_path"));
        Assert.Equal("fits", Str(item, "content_check"));
        Assert.Contains(run.GetProperty("model_calls").EnumerateArray(), c => Str(c, "kind") == "content_fit");

        var after = await OkAsync("findings", job, "--summary");
        var placed = PhotoBrief(after);
        var target = placed.GetProperty("target");
        Assert.Equal("existing_folder", Str(placed, "target_status"));
        Assert.Equal("Fotos/Skifahrt 2015", Str(target, "relative_path"));
        Assert.Equal(library, target.GetProperty("library_job_id").GetInt64());
        Assert.Equal("fits", Str(target, "content_check"));
        Assert.Contains("snowy slope", Str(target, "reason"));
        Assert.Equal("move", Str(placed, "action"));
        Assert.Equal(0, after.GetProperty("storage").GetProperty("unplaced_findings").GetInt32());
        Assert.DoesNotContain($"sfo findings targets {job}", after.GetProperty("missing_steps").EnumerateArray().Select(s => s.GetString()));

        // findings show names it as well.
        var shown = await OkAsync("findings", "show", job, Str(placed, "key"));
        Assert.Equal("Fotos/Skifahrt 2015", Str(shown.GetProperty("finding").GetProperty("target"), "relative_path"));

        // The plan takes it over: one move per photo into the ski trip folder of the library.
        await OkAsync("findings", "accept", job, Str(placed, "key"));
        // The temp folder lies in the user profile, a protected place on this machine: a fake profile inside it instead.
        Action<IServiceCollection> places = s => s.AddSingleton<IProtectedPlaces>(new FixedPlaces(Path.Combine(_dir, "profile")));
        var plan = await OkAsync(places, "plan", "create", job);
        var shownPlan = await OkAsync(places, "plan", "show", plan.GetProperty("plan_id").GetInt64().ToString(), "--finding", Str(placed, "key"));
        var actions = shownPlan.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(4, actions.Count);
        var skiFolder = Path.Combine(_library, "Fotos", "Skifahrt 2015");
        Assert.All(actions, a =>
        {
            Assert.Equal("move", Str(a, "kind"));
            Assert.Equal(skiFolder, Path.GetDirectoryName(Str(a, "target")));
            Assert.Equal(library, a.GetProperty("library_job_id").GetInt64());
            Assert.Empty(a.GetProperty("problems").EnumerateArray());
        });
    }

    /// <summary>
    /// A misplaced finding gets its content check from the match as well (https://github.com/crack666/smart_file_organizer/issues/71,
    /// rest of Issue 56): before it no place, after it the checked place, without the note that nothing was compared.
    /// </summary>
    [Fact]
    public async Task AMisplacedFinding_CarriesTheContentCheckOfTheMatch()
    {
        for (var i = 1; i <= 5; i++)
            Write(_source, $"Rechnungen 2023/2023-{i:00}_Rechnung.pdf", $"invoice {i}", new DateTime(2023, i, 3));
        Write(_source, "Rechnungen 2023/IMG_20150208_160000.jpg", "ski among invoices", new DateTime(2015, 2, 8, 16, 0, 0));
        var (library, source) = await PrepareAsync();
        var job = source.ToString();

        async Task<JsonElement> MisplacedAsync() =>
            (await OkAsync("findings", job, "--kind", "misplaced")).GetProperty("items").EnumerateArray().Single();
        var before = await MisplacedAsync();
        Assert.Equal("uncertain", Str(before, "certainty"));
        Assert.Equal("not_matched", Str(before, "target_status"));

        var (configure, _, _) = WithModel();
        await OkAsync(configure, "findings", "targets", job, "--local-model");

        var after = await MisplacedAsync();
        var target = after.GetProperty("target");
        Assert.Equal("Fotos/Skifahrt 2015", Str(target, "relative_path"));
        Assert.Equal(library, target.GetProperty("library_job_id").GetInt64());
        Assert.Equal("fits", Str(target, "content_check"));
        Assert.DoesNotContain(after.GetProperty("notes").EnumerateArray(), n => n.GetString()!.Contains("was not compared", StringComparison.Ordinal));
    }

    /// <summary>A second run on unchanged facts asks the model nothing: every finding keeps its stored match.</summary>
    [Fact]
    public async Task ASecondRunOnUnchangedFacts_CallsNoModel()
    {
        var (_, source) = await PrepareAsync();
        var (configure, model, judge) = WithModel();

        var first = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        Assert.True(first.GetProperty("matched").GetInt32() > 0);
        var asked = judge.Requests.Count;
        var described = model.Described.Count;
        Assert.True(asked > 0);

        var second = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        Assert.Equal(asked, judge.Requests.Count);
        Assert.Equal(described, model.Described.Count);
        Assert.Equal(0, second.GetProperty("matched").GetInt32());
        Assert.Equal(second.GetProperty("considered").GetInt32(), second.GetProperty("reused").GetInt32());
        Assert.Empty(second.GetProperty("model_calls").EnumerateArray());
        Assert.All(second.GetProperty("items").EnumerateArray(), i => Assert.True(i.GetProperty("reused").GetBoolean()));

        // Changed facts (the photos are described anew) are matched again.
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        await using (var conn = db.CreateConnection())
        {
            await conn.OpenAsync();
            var id = await conn.ExecuteScalarAsync<long>("SELECT id FROM file_nodes WHERE job_id = @source ORDER BY id LIMIT 1", new { source });
            await new FileFactRepository(db).ReplaceAsync(id, [.. Ski, F(FileFactKey.People, "true")]);
        }
        var third = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        Assert.Equal(1, third.GetProperty("matched").GetInt32());
    }

    /// <summary>
    /// A permanent storage with two roots: a bundle whose files lie in the second library counts as backed up, and one
    /// whose files lie in the first one as well. Until Issue 83 the bundles read only the newest single comparison.
    /// </summary>
    [Fact]
    public async Task ABundleInTheSecondOfTwoLibraries_CountsAsBackedUp()
    {
        var photos = Path.Combine(_dir, "photos");
        var videos = Path.Combine(_dir, "videos");
        var stick = Path.Combine(_dir, "stick");
        for (var i = 0; i < 3; i++)
        {
            Write(photos, $"Hochzeit 2019/IMG_{i}.jpg", $"wedding {i}", new DateTime(2019, 6, 1));
            Write(videos, $"Konzert 2020/VID_{i}.mp4", $"concert {i}", new DateTime(2020, 9, 1));
            Write(stick, $"Hochzeit 2019/IMG_{i}.jpg", $"wedding {i}", new DateTime(2019, 6, 1));
            Write(stick, $"Konzert 2020/VID_{i}.mp4", $"concert {i}", new DateTime(2020, 9, 1));
        }

        var first = (await OkAsync("scan", photos, "--role", "library")).GetProperty("job").GetProperty("id").GetInt64();
        var second = (await OkAsync("scan", videos, "--role", "library")).GetProperty("job").GetProperty("id").GetInt64();
        var source = (await OkAsync("scan", stick, "--role", "source")).GetProperty("job").GetProperty("id").GetInt64().ToString();
        await OkAsync("compare", source, "--against", first.ToString(), "--against", second.ToString());
        var build = await OkAsync("bundles", "build", source);

        var bundles = (await OkAsync("bundles", "list", source)).GetProperty("items").EnumerateArray()
            .Where(b => Str(b, "kind") == "folder").ToList();
        Assert.Equal(2, bundles.Count);
        Assert.All(bundles, b =>
        {
            var comparison = b.GetProperty("comparison");
            Assert.Equal(3, comparison.GetProperty("backed_up").GetInt64());
            Assert.False(comparison.TryGetProperty("new", out _), b.ToString());
        });
        var ids = build.GetProperty("comparison").GetProperty("library_job_ids").EnumerateArray().Select(x => x.GetInt64()).ToList();
        Assert.Equal([first, second], ids);
    }

    /// <summary>
    /// Without a model no existing folder is the target (Issue 85; until then it was the ski trip folder as uncertain): the
    /// new folder needs a name the rules cannot complete, so the finding says no_model. A later run with a model checks it.
    /// </summary>
    [Fact]
    public async Task WithoutAModel_NoExistingFolderIsTheTarget()
    {
        var (_, source) = await PrepareAsync();

        var run = await OkAsync("findings", "targets", source.ToString(), "--no-model");
        var item = run.GetProperty("items").EnumerateArray().Single(i => Str(i, "kind") == "not_backed_up");
        Assert.Equal("no_model", Str(item, "status"));
        Assert.Equal(JsonValueKind.Null, item.GetProperty("relative_path").ValueKind);
        Assert.Equal("not_checked", Str(item, "content_check"));

        var (configure, _, judge) = WithModel();
        var withModel = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        Assert.Equal(1, withModel.GetProperty("matched").GetInt32());
        Assert.Contains(judge.Requests, r => r.Task == LibraryAdviceTask.Fit);
    }

    /// <summary>
    /// Done when of Issue 85: a library that cannot be read (the share is not connected) gives a named failure, not targets.
    /// Until then the run reported success with reasons such as "the folder's files could not be described". sfo doctor
    /// names the root as well.
    /// </summary>
    [Fact]
    public async Task ALibraryThatCannotBeRead_IsANamedFailure_NotTargets()
    {
        var (library, source) = await PrepareAsync();
        // The share goes away after the scan: the folder is renamed, as if it were not connected.
        Directory.Move(_library, _library + "-weg");
        var (configure, model, judge) = WithModel();

        var (exit, doc) = await RunAsync(configure, "findings", "targets", source.ToString(), "--local-model");

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal("library_unreachable", doc.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains($"library {library}", doc.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(judge.Requests);
        Assert.Empty(model.Described);
        // Nothing was stored: the findings still wait for a match.
        var summary = await OkAsync("findings", source.ToString(), "--summary");
        Assert.Equal("not_matched", Str(PhotoBrief(summary), "target_status"));

        var (matchExit, match) = await RunAsync(configure, "library", "match", source.ToString(), "Neuer Ordner");
        Assert.Equal(ExitCodes.Failure, matchExit);
        Assert.Equal("library_unreachable", match.GetProperty("error").GetProperty("code").GetString());

        var (_, doctor) = await RunAsync(configure, "doctor");
        var checks = doctor.GetProperty("result").GetProperty("libraries").EnumerateArray().ToList();
        var check = Assert.Single(checks);
        Assert.Equal(library, check.GetProperty("job_id").GetInt64());
        Assert.False(check.GetProperty("readable").GetBoolean());
        Assert.False(doctor.GetProperty("result").GetProperty("ok").GetBoolean());

        // Connected again: the run goes through.
        Directory.Move(_library + "-weg", _library);
        var run = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        Assert.True(run.GetProperty("matched").GetInt32() > 0);
    }

    private static readonly FileFact[] Wall =
    [
        F(FileFactKey.Occasion, "everyday"), F(FileFactKey.Scene, "cracked plaster wall"), F(FileFactKey.Activity, "repair work"),
        F(FileFactKey.Setting, "indoor")
    ];

    /// <summary>Describes the source files: the ski photos as ski photos, the others as a crack in a wall.</summary>
    private async Task DescribeMixedSourceAsync(long job)
    {
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        var facts = new FileFactRepository(db);
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        foreach (var (id, name) in await conn.QueryAsync<(long, string)>("SELECT id, name FROM file_nodes WHERE job_id = @job", new { job }))
            await facts.ReplaceAsync(id, name.Contains("_1500", StringComparison.Ordinal) || name.Contains("_1530", StringComparison.Ordinal)
                                         || name.Contains("_1600", StringComparison.Ordinal) ? Wall : Ski);
    }

    /// <summary>
    /// Issue 85, finding 2 of the second real run: one finding held photos of a ski trip and of a crack in a wall, and the
    /// mixture seemed to fit everything. Now the finding is split by content: the ski photos go into the ski trip folder,
    /// the wall photos get a place of their own, the mixture as a whole none. The plan moves each file with its part, and
    /// a second run asks nothing.
    /// </summary>
    [Fact]
    public async Task AFindingOfTwoDifferentThings_IsMatchedPartByPart_AndThePlanFollowsTheParts()
    {
        // The same afternoon as the ski photos of the morning, so it is one finding: a crack in a wall at home.
        foreach (var hhmm in new[] { "1500", "1530", "1600" })
            Write(_source, $"Neuer Ordner/IMG_20150208_{hhmm}00.jpg", $"wall {hhmm}", new DateTime(2015, 2, 8, int.Parse(hhmm[..2]), int.Parse(hhmm[2..]), 0));
        var library = (await OkAsync("scan", _library, "--role", "library", "--structure-only")).GetProperty("job").GetProperty("id").GetInt64();
        var source = (await OkAsync("scan", _source, "--role", "source")).GetProperty("job").GetProperty("id").GetInt64();
        var job = source.ToString();
        await OkAsync("compare", job, "--against", library.ToString());
        await OkAsync("bundles", "build", job);
        await DescribeMixedSourceAsync(source);
        var (configure, model, judge) = WithModel();

        var run = await OkAsync(configure, "findings", "targets", job, "--local-model");
        var item = run.GetProperty("items").EnumerateArray().Single(i => Str(i, "kind") == "not_backed_up");
        Assert.Equal("split", Str(item, "status"));
        Assert.Equal(JsonValueKind.Null, item.GetProperty("relative_path").ValueKind);
        var parts = item.GetProperty("parts").EnumerateArray().ToList();
        Assert.Equal(2, parts.Count);
        var ski = parts.Single(p => p.GetProperty("files").GetInt32() == 4);
        Assert.Equal("existing_folder", Str(ski, "status"));
        Assert.Equal("Fotos/Skifahrt 2015", Str(ski, "relative_path"));
        var wall = parts.Single(p => p.GetProperty("files").GetInt32() == 3);
        Assert.NotEqual("existing_folder", Str(wall, "status"));
        Assert.Contains("wall", Str(wall, "label"));

        // The findings show the parts; the plan moves each file with its part.
        var shown = await OkAsync("findings", job, "--kind", "not_backed_up");
        var finding = shown.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("split", Str(finding, "target_status"));
        Assert.Equal(2, finding.GetProperty("target_parts").GetArrayLength());
        await OkAsync("findings", "accept", job, Str(finding, "key"));
        Action<IServiceCollection> places = s => s.AddSingleton<IProtectedPlaces>(new FixedPlaces(Path.Combine(_dir, "profile")));
        var plan = await OkAsync(places, "plan", "create", job);
        var actions = (await OkAsync(places, "plan", "show", plan.GetProperty("plan_id").GetInt64().ToString(), "--finding", Str(finding, "key")))
            .GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(7, actions.Count);
        var skiFolder = Path.Combine(_library, "Fotos", "Skifahrt 2015");
        Assert.Equal(4, actions.Count(a => Str(a, "kind") == "move" && Path.GetDirectoryName(Str(a, "target")) == skiFolder));
        // Each action says why its own part goes there, not what happens to all parts (issue 13).
        Assert.All(actions.Where(a => Path.GetDirectoryName(Str(a, "target")) == skiFolder),
            a => Assert.Contains($"move to Fotos/Skifahrt 2015 in library job {library}: {Str(ski, "reason")}", Str(a, "reason")));
        Assert.DoesNotContain(actions, a => a.GetProperty("target").ValueKind == JsonValueKind.String
                                            && Str(a, "target").Contains("_1500", StringComparison.Ordinal)
                                            && Path.GetDirectoryName(Str(a, "target")) == skiFolder);

        // A second run keeps the split and asks nothing.
        var asked = judge.Requests.Count;
        var second = await OkAsync(configure, "findings", "targets", job, "--local-model");
        Assert.Equal(0, second.GetProperty("matched").GetInt32());
        Assert.Equal(asked, judge.Requests.Count);
        Assert.Equal(2, second.GetProperty("items").EnumerateArray().Single().GetProperty("parts").GetArrayLength());
    }

    /// <summary>
    /// Issue 85, finding 5: files of a folder judged system clutter, or a whole folder of unclear worth (retention review),
    /// are not matched at all, with the reason named; no model is asked.
    /// </summary>
    [Fact]
    public async Task SystemClutterAndUnclearWorth_GetNoTarget_AndNoModelIsAsked()
    {
        var (_, source) = await PrepareAsync();
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        await using (var conn = db.CreateConnection())
        {
            await conn.OpenAsync();
            var dir = await conn.ExecuteScalarAsync<long>("SELECT id FROM directory_nodes WHERE job_id = @source AND name = 'Neuer Ordner'", new { source });
            await conn.ExecuteAsync(
                """
                INSERT INTO directory_verdicts (directory_node_id, verdict, source, retention, profile_json, judged_at)
                VALUES (@dir, 'uniform', 'model', 'review', '{}', '2026-01-01T00:00:00Z')
                """, new { dir });
        }
        var (configure, model, judge) = WithModel();

        var run = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        var item = run.GetProperty("items").EnumerateArray().Single(i => Str(i, "kind") == "not_backed_up");
        Assert.Equal("excluded", Str(item, "status"));
        Assert.Contains("worth unclear", Str(item, "reason"));
        Assert.Empty(judge.Requests);
        Assert.Empty(model.Described);

        // System clutter, asked through library match directly.
        await using (var conn = db.CreateConnection())
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("UPDATE directory_verdicts SET verdict = 'system', retention = 'disposable'");
        }
        var match = await OkAsync(configure, "library", "match", source.ToString(), "Neuer Ordner");
        Assert.Contains("system clutter", Str(match, "excluded"));
        Assert.Empty(match.GetProperty("candidates").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, match.GetProperty("new_folder").ValueKind);
    }

    /// <summary>
    /// Issue 85, finding 6: the loose photos were never described, so nothing could choose a folder by content. The match
    /// now describes a small sample itself, keeps the facts, and finds the ski trip; a second run asks nothing again.
    /// </summary>
    [Fact]
    public async Task UndescribedFiles_AreDescribedByTheMatch_AndASecondRunAsksNothing()
    {
        var library = (await OkAsync("scan", _library, "--role", "library", "--structure-only")).GetProperty("job").GetProperty("id").GetInt64();
        var source = (await OkAsync("scan", _source, "--role", "source")).GetProperty("job").GetProperty("id").GetInt64();
        await OkAsync("compare", source.ToString(), "--against", library.ToString());
        await OkAsync("bundles", "build", source.ToString());
        var (configure, model, judge) = WithModel();

        var run = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        var item = run.GetProperty("items").EnumerateArray().Single(i => Str(i, "kind") == "not_backed_up");
        Assert.Equal("existing_folder", Str(item, "status"));
        Assert.Equal("Fotos/Skifahrt 2015", Str(item, "relative_path"));
        var described = model.Described.Where(p => p.StartsWith("Neuer Ordner/", StringComparison.Ordinal)).ToList();
        Assert.InRange(described.Count, 1, 6);

        // The facts are kept like those of sfo analyze.
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        await using (var conn = db.CreateConnection())
        {
            await conn.OpenAsync();
            var withFacts = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(DISTINCT f.file_node_id) FROM file_facts f JOIN file_nodes n ON n.id = f.file_node_id WHERE n.job_id = @source AND f.fact = 'scene'",
                new { source });
            Assert.Equal(described.Count, withFacts);
        }

        var asked = model.Described.Count;
        var questions = judge.Requests.Count;
        var second = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");
        Assert.Equal(0, second.GetProperty("matched").GetInt32());
        Assert.Equal(asked, model.Described.Count);
        Assert.Equal(questions, judge.Requests.Count);
        Assert.Equal("Fotos/Skifahrt 2015", Str(second.GetProperty("items").EnumerateArray().Single(i => Str(i, "kind") == "not_backed_up"), "relative_path"));
    }

    /// <summary>
    /// A marker of the model counts in the match like one of the rules: a library file the model marked is never sampled,
    /// and what the model says about a file it marks in the same answer is not kept.
    /// </summary>
    [Fact]
    public async Task FilesTheModelMarks_AreNotSampled_AndNotDescribed()
    {
        var library = (await OkAsync("scan", _library, "--role", "library", "--structure-only")).GetProperty("job").GetProperty("id").GetInt64();
        var source = (await OkAsync("scan", _source, "--role", "source")).GetProperty("job").GetProperty("id").GetInt64();
        await OkAsync("compare", source.ToString(), "--against", library.ToString());
        await OkAsync("bundles", "build", source.ToString());
        const string known = "Fotos/Skifahrt 2015/IMG_20150207_100000.jpg";
        const string found = "Neuer Ordner/IMG_20150208_090000.jpg";
        var db = new DatabaseContext(_dbPath, NullLogger<DatabaseContext>.Instance);
        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            INSERT INTO ai_results (file_node_id, analyzed_at, sensitive_markers)
            SELECT id, '2026-12-01T10:00:00Z', 'identity' FROM file_nodes WHERE job_id = @library AND replace(relative_path, '\', '/') = @known
            """, new { library, known });
        var (configure, model, _) = WithModel(p => p is found or "Fotos/Skifahrt 2015/IMG_20150207_120000.jpg" ? SensitiveMarker.Identity : SensitiveMarker.None);

        await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");

        Assert.Contains(found, model.Described);
        Assert.Contains(model.Described, p => p.StartsWith("Fotos/Skifahrt 2015/", StringComparison.Ordinal));
        Assert.DoesNotContain(known, model.Described);
        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("""
            SELECT COUNT(*) FROM file_facts f JOIN file_nodes n ON n.id = f.file_node_id
            WHERE n.job_id = @source AND replace(n.relative_path, '\', '/') = @found
            """, new { source, found }));
        // Of the five photos of the folder one was marked before and one in the answer: at most three speak for it.
        Assert.InRange(await conn.ExecuteScalarAsync<long>(
            "SELECT described FROM folder_descriptions WHERE job_id = @library AND relative_path LIKE '%Skifahrt%'", new { library }), 1, 3);
    }

    /// <summary>Loose photos and a library of papers only: no folder, and no new folder either, on purpose (Issue 85).</summary>
    [Fact]
    public async Task PhotosAndALibraryOfPapersOnly_GiveNoTarget()
    {
        var papers = Path.Combine(_dir, "papiere");
        for (var m = 1; m <= 4; m++)
            Write(papers, $"Vertraege/vertrag_{m}.pdf", $"Vertrag {m}", new DateTime(2020, m, 1));
        var library = (await OkAsync("scan", papers, "--role", "library", "--structure-only")).GetProperty("job").GetProperty("id").GetInt64();
        var source = (await OkAsync("scan", _source, "--role", "source")).GetProperty("job").GetProperty("id").GetInt64();
        await OkAsync("compare", source.ToString(), "--against", library.ToString());
        await OkAsync("bundles", "build", source.ToString());
        await DescribeSourceAsync(source);
        var (configure, _, _) = WithModel();

        var run = await OkAsync(configure, "findings", "targets", source.ToString(), "--local-model");

        var item = run.GetProperty("items").EnumerateArray().Single(i => Str(i, "kind") == "not_backed_up");
        Assert.Equal("no_target", Str(item, "status"));
        Assert.Contains("holds no own photos and videos", Str(item, "reason"));
        Assert.Equal(JsonValueKind.Null, item.GetProperty("path").ValueKind);
    }
}
