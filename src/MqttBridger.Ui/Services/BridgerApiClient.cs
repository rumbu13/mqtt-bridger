using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MqttBridger.Ui.Services;

public sealed record StatusDto(string Version, bool MqttConnected, string PluginsDirectory, int PluginCount, int DeviceCount);

public sealed record PluginDto(
    string Id,
    string Status,
    string? LastError,
    int RestartCount,
    int DeviceCount,
    DateTimeOffset? StartedAt,
    bool StoppedByUser,
    string Directory);

public sealed record PropertyDto(
    string Id,
    string Name,
    string Datatype,
    string? Format,
    string? Unit,
    bool Settable,
    bool Retained,
    string? Value);

public sealed record NodeDto(string Id, string Name, IReadOnlyList<PropertyDto> Properties);

public sealed record DeviceDto(string Id, string Name, string Owner, string State, bool Detached, IReadOnlyList<NodeDto> Nodes);

public sealed record ConfigDto(string Content);

/// <summary>Raised when the host rejects a request; <see cref="Exception.Message"/> is meant for the user.</summary>
public sealed class BridgerApiException(string message) : Exception(message);

/// <summary>
/// Typed client for the host REST API. The API key is added by the HttpClient configuration in Program.cs.
/// </summary>
public sealed class BridgerApiClient(HttpClient http)
{
    public Task<StatusDto?> GetStatusAsync(CancellationToken cancellationToken = default) =>
        http.GetFromJsonAsync<StatusDto>("api/status", cancellationToken);

    public async Task<IReadOnlyList<PluginDto>> GetPluginsAsync(CancellationToken cancellationToken = default) =>
        await http.GetFromJsonAsync<List<PluginDto>>("api/plugins", cancellationToken) ?? [];

    public async Task<PluginDto?> GetPluginAsync(string id, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync($"api/plugins/{Uri.EscapeDataString(id)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PluginDto>(cancellationToken);
    }

    public Task RescanAsync() => PostAsync("api/plugins/rescan");

    public Task LoadAsync(string id) => PostAsync($"api/plugins/{Uri.EscapeDataString(id)}/load");

    public Task UnloadAsync(string id) => PostAsync($"api/plugins/{Uri.EscapeDataString(id)}/unload");

    public Task ReloadAsync(string id) => PostAsync($"api/plugins/{Uri.EscapeDataString(id)}/reload");

    public async Task<string> GetConfigAsync(string id, CancellationToken cancellationToken = default)
    {
        var config = await http.GetFromJsonAsync<ConfigDto>($"api/plugins/{Uri.EscapeDataString(id)}/config", cancellationToken);
        return config?.Content ?? "{}";
    }

    public async Task SaveConfigAsync(string id, string content)
    {
        using var response = await http.PutAsJsonAsync($"api/plugins/{Uri.EscapeDataString(id)}/config", new ConfigDto(content));
        await EnsureSuccessAsync(response);
    }

    public async Task<IReadOnlyList<DeviceDto>> GetDevicesAsync(string? pluginId = null, CancellationToken cancellationToken = default)
    {
        var url = pluginId is null ? "api/devices" : $"api/devices?plugin={Uri.EscapeDataString(pluginId)}";
        return await http.GetFromJsonAsync<List<DeviceDto>>(url, cancellationToken) ?? [];
    }

    public async Task SetValueAsync(string deviceId, string nodeId, string propertyId, string value)
    {
        var url = $"api/devices/{Uri.EscapeDataString(deviceId)}/{Uri.EscapeDataString(nodeId)}/{Uri.EscapeDataString(propertyId)}";
        using var response = await http.PostAsJsonAsync(url, new { value });
        await EnsureSuccessAsync(response);
    }

    private async Task PostAsync(string url)
    {
        using var response = await http.PostAsync(url, content: null);
        await EnsureSuccessAsync(response);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new BridgerApiException("The host rejected the API key (Ui:ApiKey must match Bridger:Api:ApiKey).");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new BridgerApiException(ExtractError(body) ?? $"{(int)response.StatusCode} {response.ReasonPhrase}");
    }

    private static string? ExtractError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.TryGetProperty("error", out var error))
            {
                return error.GetString();
            }

            if (root.TryGetProperty("errors", out var errors))
            {
                return string.Join("; ", errors.EnumerateObject().SelectMany(e => e.Value.EnumerateArray()).Select(e => e.GetString()));
            }

            return root.TryGetProperty("detail", out var detail) ? detail.GetString() : null;
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(body) ? null : body;
        }
    }
}
