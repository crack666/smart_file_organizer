using System.Net;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using SmartFileOrganizer.Desktop.ViewModels;
using SmartFileOrganizer.Domain.Interfaces;
using SmartFileOrganizer.Infrastructure.Ollama;

namespace SmartFileOrganizer.Desktop.Tests;

/// <summary>The model settings in the toolbar: what saving accepts, and what a refusing server says.</summary>
public sealed class ModelSettingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfo_model_settings_").FullName;

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private MainViewModel Start(HttpStatusCode answer, string body) =>
        ServiceConfigurator.Build(
                o => o.DatabasePath = Path.Combine(_dir, "data.db"),
                s => s.AddHttpClient<IOllamaService, OllamaService>()
                    .ConfigurePrimaryHttpMessageHandler(() => new FixedAnswer(answer, body)))
            .GetRequiredService<MainViewModel>();

    /// <summary>An address without http:// never reaches the file: the app did not start any more with one in it.</summary>
    [AvaloniaTheory]
    [InlineData("localhost:4000")]
    [InlineData("127.0.0.1:4000")]
    public async Task Save_RefusesAnAddressWithoutAScheme_AndKeepsTheFile(string address)
    {
        const string before = """{ "Model": { "BaseUrl": "http://model.test:4000", "ApiKeyEnv": "SFO_TEST_KEY_NOT_SET" } }""";
        File.WriteAllText(SettingsPath, before);
        var main = Start(HttpStatusCode.OK, """{"data":[]}""");

        main.OllamaBaseUrl = address;
        await main.SaveOllamaSettingsCommand.ExecuteAsync(null);

        Assert.Contains("http://", main.OllamaStatusText, StringComparison.Ordinal);
        Assert.StartsWith("Saving the model settings failed", main.OllamaStatusText, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(SettingsPath));
    }

    /// <summary>With such an address already in the file, the app starts, says so, and saving a good one repairs it.</summary>
    [AvaloniaFact]
    public async Task AnUnusableAddressInTheFile_DoesNotStopTheApp_AndCanBeCorrected()
    {
        File.WriteAllText(SettingsPath, """{ "Model": { "BaseUrl": "127.0.0.1:4000" } }""");
        var main = Start(HttpStatusCode.OK, """{"data":[]}""");

        await main.RefreshOllamaModelsCommand.ExecuteAsync(null);
        Assert.Contains("'127.0.0.1:4000' is not an address", main.OllamaStatusText, StringComparison.Ordinal);

        main.OllamaBaseUrl = "http://127.0.0.1:4000";
        await main.SaveOllamaSettingsCommand.ExecuteAsync(null);
        Assert.Contains("http://127.0.0.1:4000", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task MissingKey_IsNamedInTheStatusLine()
    {
        File.WriteAllText(SettingsPath, """{ "Model": { "ApiKeyEnv": "SFO_TEST_KEY_NOT_SET" } }""");
        var main = Start(HttpStatusCode.Unauthorized, "{}");

        await main.RefreshOllamaModelsCommand.ExecuteAsync(null);

        Assert.Contains("HTTP 401", main.OllamaStatusText, StringComparison.Ordinal);
        Assert.Contains("SFO_TEST_KEY_NOT_SET", main.OllamaStatusText, StringComparison.Ordinal);
    }

    /// <summary>Loading the model list (also at the start) has nothing to do with a scan: it used to mark one as ended.</summary>
    [AvaloniaFact]
    public async Task LoadingTheModels_LeavesARunningScanRunning()
    {
        var main = Start(HttpStatusCode.OK, """{"data":[{"id":"some-model"}]}""");
        main.IsScanRunning = true;

        await main.RefreshOllamaModelsCommand.ExecuteAsync(null);

        Assert.Single(main.AvailableOllamaModels);
        Assert.True(main.IsScanRunning);
    }

    private sealed class FixedAnswer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
