using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SmartFileOrganizer.Application.Duplicates;
using SmartFileOrganizer.Application.Library;
using SmartFileOrganizer.Application.Media;
using SmartFileOrganizer.Application.Bundles;
using SmartFileOrganizer.Application.Evaluation;
using SmartFileOrganizer.Application.Exchange;
using SmartFileOrganizer.Application.Decisions;
using SmartFileOrganizer.Application.Findings;
using SmartFileOrganizer.Application.Places;
using SmartFileOrganizer.Application.Plans;
using SmartFileOrganizer.Application.Sensitivity;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Domain.Interfaces;
using SmartFileOrganizer.Infrastructure;
using SmartFileOrganizer.Infrastructure.Content;
using SmartFileOrganizer.Infrastructure.ModelServer;
using SmartFileOrganizer.Infrastructure.Ollama;
using SmartFileOrganizer.Infrastructure.Persistence;
using SmartFileOrganizer.Scanning.Engine;

namespace SmartFileOrganizer.Hosting;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything except the user interface: configuration, SQLite repositories,
    /// scanning, Ollama client, evidence extraction and all application services.
    /// </summary>
    /// <remarks>
    /// Callers add their own logging providers (the core only registers the logging
    /// infrastructure) and must call <see cref="InitializeSmartFileOrganizerDatabaseAsync"/>
    /// on the built provider before using any repository.
    /// To substitute a service (for example a fake <see cref="IOllamaService"/> in tests),
    /// register the replacement after this call.
    /// </remarks>
    public static IServiceCollection AddSmartFileOrganizerCore(
        this IServiceCollection services,
        Action<SmartFileOrganizerHostOptions>? configure = null)
    {
        var options = new SmartFileOrganizerHostOptions();
        configure?.Invoke(options);
        var paths = SmartFileOrganizerPaths.Resolve(options);

        services.AddSingleton(paths);
        services.AddLogging();

        // Configuration: shipped defaults, a default model server address from the environment, then the user's overrides
        Directory.CreateDirectory(Path.GetDirectoryName(paths.SettingsPath)!);
        var builder = new ConfigurationBuilder()
            .SetBasePath(options.AppSettingsDirectory ?? AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: options.ReloadSettingsOnChange);
        if (Environment.GetEnvironmentVariable(SmartFileOrganizerHostOptions.OllamaUrlVariable) is { Length: > 0 } ollamaUrl)
            builder.AddInMemoryCollection([new KeyValuePair<string, string?>("Ollama:BaseUrl", ollamaUrl)]);
        var configuration = builder
            .AddJsonFile(paths.SettingsPath, optional: true, reloadOnChange: options.ReloadSettingsOnChange)
            .Build();
        services.TryAddSingleton<IConfiguration>(configuration);

        // Database
        services.AddSingleton(sp =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(paths.DatabasePath)!);
            return new DatabaseContext(paths.DatabasePath, sp.GetRequiredService<ILogger<DatabaseContext>>());
        });

        // Repositories
        services.AddSingleton<IScanJobRepository, ScanJobRepository>();
        services.AddSingleton<IFileRepository, FileRepository>();
        services.AddSingleton<IDirectoryRepository, DirectoryRepository>();
        services.AddSingleton<IClassificationRepository, ClassificationRepository>();
        services.AddSingleton<IFileFactRepository, FileFactRepository>();
        services.AddSingleton<IUserOverrideRepository, UserOverrideRepository>();
        services.AddSingleton<IDirectoryClassificationRepository, DirectoryClassificationRepository>();
        services.AddSingleton<IJobStatisticsRepository, JobStatisticsRepository>();
        services.AddSingleton<IDirectoryVerdictRepository, DirectoryVerdictRepository>();
        services.AddSingleton<IDirectoryOverrideRepository, DirectoryOverrideRepository>();
        services.AddSingleton<IJobReadRepository, JobReadRepository>();
        services.AddSingleton<IContentComparisonRepository, ContentComparisonRepository>();
        services.AddSingleton<IDirectorySampleRepository, DirectorySampleRepository>();
        services.AddSingleton<ILibraryRepository, LibraryRepository>();
        services.AddSingleton<IEvalCaseRepository, EvalCaseRepository>();
        services.AddSingleton<IEvalRunRepository, EvalRunRepository>();
        services.AddSingleton<IContentStoreRepository, ContentStoreRepository>();

        // Infrastructure
        services.AddSingleton<IFileSystemAccessor, FileSystemAccessor>();
        services.AddSingleton<FileContentExtractor>();
        services.AddSingleton(_ => new VideoFrameExtractor());
        // Kind and origin of a video from container, name and companions, without a model (Issue 103).
        services.TryAddSingleton<IVideoOriginReader, VideoOriginReader>();
        // Origin of an image and kind of an audio file, for sfo facts refresh (Issue 103).
        services.TryAddSingleton<IMediaOriginReader, MediaOriginReader>();
        services.AddSingleton<IClassificationInputPreparer>(sp => new AiClassificationInputPreparer(
            sp.GetRequiredService<FileContentExtractor>(),
            sp.GetRequiredService<OllamaOptions>(),
            sp.GetRequiredService<VideoFrameExtractor>(),
            sp.GetRequiredService<IVideoOriginReader>()));
        services.AddSingleton<VideoFactRefreshService>();
        services.AddSingleton<IContentHasher, ContentHasher>();
        services.TryAddSingleton<IFreeSpaceProbe, FreeSpaceProbe>();
        services.TryAddSingleton<ILibraryRootProbe>(SmartFileOrganizer.Application.Library.FileSystemLibraryRootProbe.Instance);

        // Model connection: an OpenAI-compatible server by default, Ollama when the settings say so
        // (https://github.com/crack666/smart_file_organizer/issues/145). The shipped appsettings.json names neither
        // provider nor address nor model, so whatever is set here comes from the user.
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var ollama = configuration.GetSection("Ollama");
            var configured = ollama.Get<OllamaOptions>() ?? new OllamaOptions();
            // The binder writes a default it read back as if it had been set; only a named address is one.
            configured.BaseUrl = ollama["BaseUrl"];
            configured.FallbackBaseUrl = Environment.GetEnvironmentVariable(SmartFileOrganizerHostOptions.ModelUrlVariable)
                is { Length: > 0 } modelUrl ? modelUrl : null;
            configured.Provider = ModelProviders.FromSettings(ollama["Provider"], ollama["BaseUrl"], ollama["Model"]);
            var model = configuration.GetSection("Model");
            model.Get<ModelSection>()?.ApplyTo(configured);
            configured.ExtraBody = ReadExtra(model.GetSection("ExtraBody"));
            configured.Provider = ModelProviders.Canonical(configured.Provider);
            return configured;
        });
        // Section "ModelServer": retries and waiting for a model server that went away
        // (https://github.com/crack666/smart_file_organizer/issues/63); provider-independent.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("ModelServer").Get<ModelServerOptions>() ?? new ModelServerOptions());
        services.AddSingleton<IModelServerWaitRepository, ModelServerWaitRepository>();
        // Calls and tokens per kind for this process; the typed client below gets it through its constructor.
        services.TryAddSingleton<ModelUsageMeter>();
        services.AddHttpClient<IOllamaService, OllamaService>((sp, client) =>
        {
            var opts = sp.GetRequiredService<OllamaOptions>();
            client.BaseAddress = new Uri(opts.BaseUrl);
            // Every call sets its own limit (Ollama.TimeoutSeconds per attempt, longer for loading the model).
            // The client default of 100 s used to cut every call short of the 180 s configured.
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        services.AddHttpClient<ILibraryAdvisor, OllamaLibraryAdvisor>((sp, client) =>
        {
            var opts = sp.GetRequiredService<OllamaOptions>();
            client.BaseAddress = new Uri(opts.BaseUrl);
            // The advisor applies its own, longer timeout per call.
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        services.AddSingleton(sp => new OllamaSettingsService(
            sp.GetRequiredService<OllamaOptions>(),
            paths.SettingsPath));

        // Scanning
        services.AddSingleton<IScanEngine, ScanEngine>();
        services.AddSingleton<IScopedRefreshService, ScopedRefreshService>();

        // Application services
        services.AddSingleton<ScanJobService>();
        services.AddSingleton<JobStatusService>();
        services.AddSingleton<FileQueryService>();
        services.AddSingleton<DirectoryQueryService>();
        services.AddSingleton<JobReadService>();
        services.AddSingleton<JobSearchService>();
        services.AddSingleton<LibraryService>();
        services.AddSingleton<ClassificationService>(sp => new ClassificationService(
            sp.GetRequiredService<IFileRepository>(),
            sp.GetRequiredService<IClassificationRepository>(),
            sp.GetRequiredService<IFileFactRepository>(),
            sp.GetRequiredService<IClassificationInputPreparer>(),
            sp.GetRequiredService<IOllamaService>(),
            sp.GetRequiredService<DirectorySamplingService>(),
            () => sp.GetRequiredService<OllamaOptions>().MaxParallelRequests,
            sp.GetRequiredService<ILogger<ClassificationService>>(),
            sp.GetRequiredService<SecondCheckOptions>(),
            sp.GetRequiredService<IUserOverrideRepository>(),
            sp.GetRequiredService<ContentStoreService>()));
        // Assessments by content across jobs (https://github.com/crack666/smart_file_organizer/issues/38).
        services.AddSingleton<ContentStoreService>(sp => new ContentStoreService(
            sp.GetRequiredService<IContentStoreRepository>(),
            sp.GetRequiredService<IContentComparisonRepository>(),
            sp.GetRequiredService<IContentHasher>(),
            sp.GetRequiredService<IUserOverrideRepository>(),
            sp.GetRequiredService<IFileRepository>(),
            sp.GetRequiredService<ILogger<ContentStoreService>>()));
        // Section "SecondCheck": when an uncertain or contradicted result is checked again.
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("SecondCheck").Get<SecondCheckOptions>() ?? new SecondCheckOptions());
        services.AddSingleton(sp =>
        {
            // Section "Sampling"; the sample size used to live under "Ollama" and is still read from there.
            var section = sp.GetRequiredService<IConfiguration>().GetSection("Sampling");
            var analysis = section.Get<DirectoryAnalysisOptions>() ?? new DirectoryAnalysisOptions();
            if (section["MaxSamplesPerDirectory"] is null)
                analysis.MaxSamplesPerDirectory = sp.GetRequiredService<OllamaOptions>().MaxSamplesPerDirectory;
            return analysis;
        });
        services.AddSingleton<DirectorySamplingService>();
        services.AddSingleton<DirectoryPreAssessmentService>(sp => new DirectoryPreAssessmentService(
            sp.GetRequiredService<IDirectoryRepository>(),
            sp.GetRequiredService<IFileRepository>(),
            sp.GetRequiredService<IDirectoryClassificationRepository>(),
            sp.GetRequiredService<IDirectoryVerdictRepository>(),
            sp.GetRequiredService<IOllamaService>(),
            () => sp.GetRequiredService<OllamaOptions>().MaxParallelRequests,
            sp.GetRequiredService<DirectoryAnalysisOptions>(),
            sp.GetRequiredService<ILogger<DirectoryPreAssessmentService>>(),
            // The same dump patterns as the bundles (Bundles:PatternsFile), so both recognise the same dumps.
            sp.GetRequiredService<BundleOptions>().PatternsFile is { } patternsFile
                ? BundlePatterns.Load(patternsFile)
                : BundlePatterns.Default));
        services.AddSingleton<DirectorySummaryService>(sp => new DirectorySummaryService(
            sp.GetRequiredService<IDirectoryRepository>(),
            sp.GetRequiredService<IFileRepository>(),
            sp.GetRequiredService<IDirectoryClassificationRepository>(),
            sp.GetRequiredService<IClassificationRepository>(),
            sp.GetRequiredService<IDirectoryVerdictRepository>(),
            sp.GetRequiredService<IDirectorySampleRepository>(),
            sp.GetRequiredService<IOllamaService>(),
            () => sp.GetRequiredService<OllamaOptions>().MaxParallelRequests,
            sp.GetRequiredService<ILogger<DirectorySummaryService>>()));
        services.AddSingleton<SmartFileOrganizer.Application.Sensitivity.SensitiveRulesBackfill>();
        services.AddSingleton<BackedUpSkipService>();
        services.AddSingleton<AiClassificationCoordinator>();
        services.AddSingleton<ReviewService>();
        services.AddSingleton<DirectoryReviewService>();
        services.AddSingleton<EvalCaseService>();
        services.AddSingleton<EvalRunService>();
        services.AddSingleton<CorpusEvaluator>();
        services.AddSingleton<TargetEvaluator>();
        services.AddSingleton<ScanExportService>();
        services.AddSingleton<ExchangeExportService>();
        services.AddSingleton<ExchangeImportService>();
        services.AddSingleton<FocusedRescanService>();
        services.AddSingleton<ContentComparisonService>();

        // Section "Sensitive": what of a marked file the output shows (https://github.com/crack666/smart_file_organizer/issues/99).
        // Read by every read command, the candidates and the folder view; never by what goes to the model.
        services.AddSingleton(sp => SensitiveOutputOptions.FromSetting(
            sp.GetRequiredService<IConfiguration>()[$"{SensitiveOutputOptions.Section}:Disclosure"]));

        // Duplicates over a whole holding (https://github.com/crack666/smart_file_organizer/issues/87): reports only.
        services.AddSingleton<IDuplicateRepository, DuplicateRepository>();
        services.AddSingleton<DuplicateService>();

        // Bundles (https://github.com/crack666/smart_file_organizer/issues/39)
        services.AddSingleton<IBundleRepository, BundleRepository>();
        services.AddSingleton<ICaptureInfoSource, FileFactCaptureInfoSource>();
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("Bundles").Get<BundleOptions>() ?? new BundleOptions());
        services.AddSingleton<BundleService>();

        // Target map and target proposals (https://github.com/crack666/smart_file_organizer/issues/25). The patterns
        // files lie next to the database, so a scratch database never touches the real ones.
        services.AddSingleton(sp =>
        {
            var match = sp.GetRequiredService<IConfiguration>().GetSection("LibraryMatch").Get<LibraryMatchOptions>() ?? new LibraryMatchOptions();
            match.PatternsDirectory ??= Path.Combine(Path.GetDirectoryName(paths.DatabasePath)!, "library-patterns");
            // Hints of a person about a library (Issue 103), next to the database as well; only read, never written.
            match.HintsDirectory ??= Path.Combine(Path.GetDirectoryName(paths.DatabasePath)!, "library-hints");
            return match;
        });
        // Content of targets (https://github.com/crack666/smart_file_organizer/issues/56): candidate folders are described
        // from a sample of their own files; another source of descriptions is one more IFolderDescriptionSource.
        services.AddSingleton<IFolderDescriptionRepository, FolderDescriptionRepository>();
        services.AddSingleton<IFolderDescriptionSource, SampleFolderDescriptionSource>();
        services.TryAddSingleton<IContentFitJudge, ModelContentFitJudge>();
        services.AddSingleton<LibraryTargetService>();

        // Findings (https://github.com/crack666/smart_file_organizer/issues/26): computed from stored data, only
        // decisions are stored. The advisor is the seam for the content check of target folders.
        services.AddSingleton<IFindingDecisionRepository, FindingDecisionRepository>();
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("Findings").Get<FindingOptions>() ?? new FindingOptions());
        services.AddSingleton<IFindingTargetAdvisor, LibraryFindingTargetAdvisor>();
        services.AddSingleton<FindingService>();
        // Target match per finding (https://github.com/crack666/smart_file_organizer/issues/83): the match of
        // sfo library match for every finding that should move, stored per finding.
        services.AddSingleton<IFindingTargetRepository, FindingTargetRepository>();
        services.AddSingleton<FindingTargetService>();

        // Facts for a controlling model and its decisions (https://github.com/crack666/smart_file_organizer/issues/95):
        // candidates without a model call, decisions checked like plan targets and stored with decided_by controller.
        services.AddSingleton<InboxNames>();
        services.AddSingleton<FindingCandidateService>();
        services.AddSingleton<FindingPlacementService>();

        // Stage 2, deciding (https://github.com/crack666/smart_file_organizer/issues/37): rules over stored facts and
        // results; no model service is injected.
        services.AddSingleton<IFileDecisionRepository, FileDecisionRepository>();
        services.AddSingleton<DecisionService>();

        // Plans (https://github.com/crack666/smart_file_organizer/issues/11): actions from accepted findings, changed and
        // confirmed; nothing is executed. Section "Plan": managed areas and further protected places.
        services.AddSingleton<IPlanRepository, PlanRepository>();
        services.TryAddSingleton<IProtectedPlaces, ProtectedPlaces>();
        services.AddSingleton(sp =>
            sp.GetRequiredService<IConfiguration>().GetSection("Plan").Get<PlanOptions>() ?? new PlanOptions());
        services.AddSingleton<PlanService>();

        // Executing and taking back a plan (https://github.com/crack666/smart_file_organizer/issues/12): copies checked
        // by full checksum, originals into a hold folder, a journal per step. The hooks are empty; tests cut runs off there.
        services.AddSingleton<IPlanJournal, PlanJournalRepository>();
        services.TryAddSingleton<PlanExecutionHooks>();
        services.AddSingleton<PlanExecutor>();

        // Memory (https://github.com/crack666/smart_file_organizer/issues/86): known places, refresh against the previous
        // job of a place, the move history and the notices a scan finds.
        services.AddSingleton<IPlaceRepository, PlaceRepository>();
        services.TryAddSingleton<IVolumeProbe, VolumeProbe>();
        services.AddSingleton<PlaceService>();

        return services;
    }

    /// <summary>Creates the database if needed and applies pending schema steps. Returns the schema version.</summary>
    public static Task<int> InitializeSmartFileOrganizerDatabaseAsync(
        this IServiceProvider services, CancellationToken ct = default)
    {
        return services.GetRequiredService<DatabaseContext>().InitializeAsync(ct);
    }

    /// <summary>The <c>Model.ExtraBody</c> object as JSON. The configuration provider stores every leaf as text.</summary>
    private static JsonObject? ReadExtra(IConfigurationSection section)
    {
        if (!section.Exists())
            return null;
        var node = ReadNode(section);
        return node is JsonObject obj && obj.Count > 0 ? obj : null;
    }

    private static JsonNode? ReadNode(IConfigurationSection section)
    {
        var children = section.GetChildren().ToList();
        if (children.Count == 0)
        {
            var text = section.Value;
            if (text is null)
                return null;
            if (text is "true" or "True")
                return true;
            if (text is "false" or "False")
                return false;
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
                && integer.ToString(CultureInfo.InvariantCulture) == text)
                return integer;
            if (text.Contains('.', StringComparison.Ordinal)
                && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return number;
            return text;
        }

        if (children.All(child => int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            var array = new JsonArray();
            foreach (var child in children)
                array.Add(ReadNode(child));
            return array;
        }

        var obj = new JsonObject();
        foreach (var child in children)
            obj[child.Key] = ReadNode(child);
        return obj;
    }
}
