using System.Text.Json;
using System.Text.Json.Nodes;
using SmartFileOrganizer.Application.Services;
using SmartFileOrganizer.Infrastructure.Ollama;

namespace SmartFileOrganizer.Hosting;

/// <summary>Persists the user-changeable model settings to the resolved settings file.</summary>
public class OllamaSettingsService
{
    private readonly OllamaOptions _options;
    private readonly string _settingsPath;

    public OllamaSettingsService(OllamaOptions options, string settingsPath)
    {
        _options = options;
        _settingsPath = settingsPath;
    }

    /// <summary>
    /// Writes the connection (provider, address, model, parallel calls) to <c>Model</c> and the rest to <c>Ollama</c>.
    /// Everything else in the file stays: until 23.12.2026 saving dropped the section <c>Model</c>, and with it the
    /// provider and the key. The connection leaves <c>Ollama</c>, where an address without a provider means Ollama.
    /// </summary>
    public async Task SaveAsync(CancellationToken ct = default)
    {
        var root = await ReadAsync(ct);

        var model = Section(root, "Model");
        model["Provider"] = _options.Provider;
        model["BaseUrl"] = _options.BaseUrl;
        model["Model"] = _options.Model;
        model["Parallel"] = _options.MaxParallelRequests;

        var ollama = Section(root, "Ollama");
        foreach (var moved in new[] { "Provider", "BaseUrl", "Model", "MaxParallelRequests" })
            ollama.Remove(moved);
        ollama["TimeoutSeconds"] = _options.TimeoutSeconds;
        ollama["MaxRetries"] = _options.MaxRetries;
        ollama["KeepAlive"] = _options.KeepAlive;
        ollama["SummaryLanguage"] = _options.SummaryLanguage;
        ollama["SystemPrompt"] = _options.SystemPrompt;

        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        await WholeFile.WriteTextAsync(_settingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
    }

    /// <summary>The file as it is; empty when there is none. Keys are matched like the configuration does, without case.</summary>
    private async Task<JsonObject> ReadAsync(CancellationToken ct)
    {
        var ignoreCase = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
        if (!File.Exists(_settingsPath))
            return new JsonObject(ignoreCase);
        var text = await File.ReadAllTextAsync(_settingsPath, ct);
        var node = JsonNode.Parse(text, ignoreCase,
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return node as JsonObject ?? new JsonObject(ignoreCase);
    }

    private static JsonObject Section(JsonObject root, string name)
    {
        if (root[name] is JsonObject section)
            return section;
        section = new JsonObject(root.Options);
        root[name] = section;
        return section;
    }
}
