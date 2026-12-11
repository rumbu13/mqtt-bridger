using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using MqttBridger.Devices;
using MqttBridger.Host.Configuration;
using MqttBridger.Host.Homie;
using MqttBridger.Host.Plugins;

namespace MqttBridger.Host.Control;

public enum BridgerCommand
{
    Rescan,
}

public enum PluginCommand
{
    Load,
    Unload,
    Reload,
}

/// <summary>
/// The Bridger's own Homie device (the root of every plugin device). It reports plugin status
/// and accepts commands on <c>{base}/{root}/bridger/command/set</c> and <c>{base}/{root}/plugin-{id}/command/set</c>.
/// </summary>
public sealed class ControlDevice(
    IOptions<BridgerOptions> options,
    HomieDeviceRegistry registry,
    PluginManager plugins,
    ILogger<ControlDevice> logger) : BackgroundService
{
    private const string BridgerNode = "bridger";
    private const string PluginNodePrefix = "plugin-";

    private readonly HomieOptions _homie = options.Value.Homie;
    private readonly Channel<bool> _refresh = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private string[] _registeredPluginIds = [];
    private DeviceRuntime? _device;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await registry.StartAsync(cancellationToken);
        await RegisterAsync(cancellationToken);
        await _device!.SetStateAsync(DeviceState.Ready, cancellationToken);

        plugins.PluginsChanged += RequestRefresh;
        registry.DevicesChanged += RequestRefresh;

        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        plugins.PluginsChanged -= RequestRefresh;
        registry.DevicesChanged -= RequestRefresh;

        await base.StopAsync(cancellationToken);
        await registry.ShutdownAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var _ in _refresh.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await RefreshAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Refreshing the control device failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RequestRefresh() => _refresh.Writer.TryWrite(true);

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var ids = plugins.Plugins.Select(p => p.Id).ToArray();
        if (!ids.SequenceEqual(_registeredPluginIds))
        {
            await RegisterAsync(cancellationToken);
        }
        else
        {
            await PublishValuesAsync(cancellationToken);
        }
    }

    private async Task RegisterAsync(CancellationToken cancellationToken)
    {
        var current = plugins.Plugins;
        var builder = DeviceBuilder.Create(_homie.RootDeviceId, _homie.RootDeviceName)
            .Type("bridge")
            .Manufacturer("MQTT Bridger")
            .Model("MQTT Bridger host")
            .Node(BridgerNode, "Bridger", node => node
                .Property<string>("version", p => p.Name("Version")
                    .HomeAssistant(new HomeAssistantHints { EntityCategory = "diagnostic" }))
                .Property<int>("plugins", p => p.Name("Plugins")
                    .HomeAssistant(new HomeAssistantHints { EntityCategory = "diagnostic" }))
                .Property<int>("devices", p => p.Name("Devices")
                    .HomeAssistant(new HomeAssistantHints { EntityCategory = "diagnostic" }))
                .Property<BridgerCommand>("command", p => p.Name("Command").NotRetained()
                    .OnSet(async (request, ct) => await HandleBridgerCommandAsync(request.Value))));

        foreach (var plugin in current)
        {
            var pluginId = plugin.Id;
            builder.Node(PluginNodePrefix + pluginId, $"Plugin {pluginId}", "plugin", node => node
                .Property<PluginStatus>("status", p => p.Name("Status"))
                .Property<int>("devices", p => p.Name("Devices"))
                .Property<int>("restarts", p => p.Name("Restarts")
                    .HomeAssistant(new HomeAssistantHints { EntityCategory = "diagnostic" }))
                .Property<string>("error", p => p.Name("Last error")
                    .HomeAssistant(new HomeAssistantHints { EntityCategory = "diagnostic" }))
                .Property<PluginCommand>("command", p => p.Name("Command").NotRetained()
                    .OnSet(async (request, ct) => await HandlePluginCommandAsync(pluginId, request.Value))));
        }

        _device = await registry.RegisterAsync(HomieDeviceRegistry.HostOwner, builder.Build(), cancellationToken);
        _registeredPluginIds = current.Select(p => p.Id).ToArray();

        await PublishValuesAsync(cancellationToken);
    }

    private async Task PublishValuesAsync(CancellationToken cancellationToken)
    {
        if (_device is null)
        {
            return;
        }

        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        var current = plugins.Plugins;

        await _device.Property<string>(BridgerNode, "version").PublishAsync(version.Split('+')[0], cancellationToken);
        await _device.Property<int>(BridgerNode, "plugins").PublishAsync(current.Count, cancellationToken);
        await _device.Property<int>(BridgerNode, "devices").PublishAsync(registry.Devices.Count - 1, cancellationToken);

        foreach (var plugin in current.Where(p => _registeredPluginIds.Contains(p.Id)))
        {
            var node = PluginNodePrefix + plugin.Id;
            await _device.Property<PluginStatus>(node, "status").PublishAsync(plugin.Status, cancellationToken);
            await _device.Property<int>(node, "devices").PublishAsync(plugin.DeviceCount, cancellationToken);
            await _device.Property<int>(node, "restarts").PublishAsync(plugin.RestartCount, cancellationToken);
            await _device.Property<string>(node, "error").PublishAsync(plugin.LastError ?? string.Empty, cancellationToken);
        }
    }

    private async Task HandleBridgerCommandAsync(BridgerCommand command)
    {
        logger.LogInformation("MQTT command: {Command}", command);

        if (command == BridgerCommand.Rescan)
        {
            await plugins.RescanAsync();
        }
    }

    private async Task HandlePluginCommandAsync(string pluginId, PluginCommand command)
    {
        logger.LogInformation("MQTT command for plugin {PluginId}: {Command}", pluginId, command);

        _ = command switch
        {
            PluginCommand.Load => await plugins.LoadAsync(pluginId),
            PluginCommand.Unload => await plugins.UnloadAsync(pluginId),
            PluginCommand.Reload => await plugins.ReloadAsync(pluginId),
            _ => false,
        };
    }
}
