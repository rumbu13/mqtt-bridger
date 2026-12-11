using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MqttBridger.Host.Configuration;
using MqttBridger.Host.Homie;
using MqttBridger.Host.Mqtt;
using MqttBridger.Host.Plugins;

namespace MqttBridger.Host.Api;

public sealed record StatusDto(string Version, bool MqttConnected, string PluginsDirectory, int PluginCount, int DeviceCount);

public sealed record PluginDto(
    string Id,
    PluginStatus Status,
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

public sealed record SetValueDto(string Value);

/// <summary>
/// REST API used by the separate Blazor UI (and anything else). Protected by the <c>X-Api-Key</c> header.
/// </summary>
public static class ApiEndpoints
{
    public const string ApiKeyHeader = "X-Api-Key";

    public static IEndpointRouteBuilder MapBridgerApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(RequireApiKeyAsync);

        api.MapGet("/status", GetStatus);

        var pluginsGroup = api.MapGroup("/plugins");
        pluginsGroup.MapGet("/", (PluginManager plugins) => plugins.Plugins.Select(ToDto));
        pluginsGroup.MapGet("/{id}", (string id, PluginManager plugins) =>
            plugins.Find(id) is { } plugin ? Results.Ok(ToDto(plugin)) : Results.NotFound());
        pluginsGroup.MapPost("/rescan", async (PluginManager plugins) =>
        {
            await plugins.RescanAsync();
            return Results.NoContent();
        });
        pluginsGroup.MapPost("/{id}/load", async (string id, PluginManager plugins) =>
            await plugins.LoadAsync(id) ? Results.NoContent() : Results.NotFound());
        pluginsGroup.MapPost("/{id}/unload", async (string id, PluginManager plugins) =>
            await plugins.UnloadAsync(id) ? Results.NoContent() : Results.NotFound());
        pluginsGroup.MapPost("/{id}/reload", async (string id, PluginManager plugins) =>
            await plugins.ReloadAsync(id) ? Results.NoContent() : Results.NotFound());
        pluginsGroup.MapGet("/{id}/config", GetConfigAsync);
        pluginsGroup.MapPut("/{id}/config", PutConfigAsync);

        var devicesGroup = api.MapGroup("/devices");
        devicesGroup.MapGet("/", (HomieDeviceRegistry registry, string? plugin) =>
            registry.Devices
                .Where(d => plugin is null || d.Owner == plugin)
                .OrderBy(d => d.Owner != HomieDeviceRegistry.HostOwner)
                .ThenBy(d => d.Id)
                .Select(ToDto));
        devicesGroup.MapGet("/{id}", (string id, HomieDeviceRegistry registry) =>
            registry.Find(id) is { } device ? Results.Ok(ToDto(device)) : Results.NotFound());
        devicesGroup.MapPost("/{id}/{node}/{property}", SetValueAsync);

        return app;
    }

    private static StatusDto GetStatus(PluginManager plugins, HomieDeviceRegistry registry, IMqttTransport mqtt)
    {
        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        return new StatusDto(version.Split('+')[0], mqtt.IsConnected, plugins.PluginsDirectory, plugins.Plugins.Count, registry.Devices.Count(d => d.Owner != HomieDeviceRegistry.HostOwner));
    }

    private static async Task<IResult> GetConfigAsync(string id, PluginManager plugins)
    {
        if (plugins.Find(id) is not { } plugin)
        {
            return Results.NotFound();
        }

        var path = plugins.ConfigPath(plugin);
        var content = File.Exists(path) ? await File.ReadAllTextAsync(path) : "{}";
        return Results.Ok(new ConfigDto(content));
    }

    /// <summary>Writes <c>config.json</c>; the folder watcher then reloads the plugin.</summary>
    private static async Task<IResult> PutConfigAsync(string id, ConfigDto config, PluginManager plugins)
    {
        if (plugins.Find(id) is not { } plugin)
        {
            return Results.NotFound();
        }

        try
        {
            using var _ = JsonDocument.Parse(config.Content, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["content"] = [ex.Message] });
        }

        await File.WriteAllTextAsync(plugins.ConfigPath(plugin), config.Content);
        return Results.NoContent();
    }

    private static async Task<IResult> SetValueAsync(
        string id,
        string node,
        string property,
        SetValueDto body,
        HomieDeviceRegistry registry,
        CancellationToken cancellationToken)
    {
        var result = await registry.SetAsync(id, node, property, body.Value, cancellationToken);

        return result.Outcome switch
        {
            SetOutcome.Accepted => Results.NoContent(),
            SetOutcome.UnknownProperty => Results.NotFound(),
            SetOutcome.NotSettable => Results.BadRequest(new { error = "Property is not settable." }),
            SetOutcome.InvalidPayload => Results.BadRequest(new { error = result.Error }),
            _ => Results.Problem(result.Error),
        };
    }

    private static PluginDto ToDto(PluginHost plugin) => new(
        plugin.Id,
        plugin.Status,
        plugin.LastError,
        plugin.RestartCount,
        plugin.DeviceCount,
        plugin.StartedAt,
        plugin.StoppedByUser,
        plugin.SourceDirectory);

    private static DeviceDto ToDto(DeviceRuntime device)
    {
        var definition = device.IsDetached ? null : device.Definition;

        var nodes = definition?.Nodes.Select(node => new NodeDto(
            node.Id,
            node.Name,
            node.Properties.Select(p => new PropertyDto(
                p.Id,
                p.Name,
                p.Datatype.ToString().ToLowerInvariant(),
                p.Format,
                p.Unit,
                p.Settable,
                p.Retained,
                device.GetValue(node.Id, p.Id))).ToArray())).ToArray() ?? [];

        return new DeviceDto(device.Id, device.Name, device.Owner, device.State.ToString().ToLowerInvariant(), device.IsDetached, nodes);
    }

    private static async ValueTask<object?> RequireApiKeyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var expected = context.HttpContext.RequestServices.GetRequiredService<IOptions<BridgerOptions>>().Value.Api.ApiKey;

        if (!string.IsNullOrEmpty(expected))
        {
            var provided = context.HttpContext.Request.Headers[ApiKeyHeader].ToString();
            var matches = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));

            if (!matches)
            {
                return Results.Unauthorized();
            }
        }

        return await next(context);
    }
}
