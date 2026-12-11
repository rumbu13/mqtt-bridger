using Microsoft.Extensions.Logging;
using MqttBridger.Devices;

namespace MqttBridger.Plugins;

/// <summary>
/// A bridge between a device or service and MQTT. The host creates one instance per plugin folder,
/// binds and validates its options from <c>config.json</c>, then calls <see cref="StartAsync"/>.
/// Any config change stops and disposes the instance and starts a fresh one.
/// </summary>
/// <remarks>Derive from <see cref="BridgePlugin{TOptions}"/> or <see cref="BridgePlugin"/> rather than implementing this directly.</remarks>
public interface IBridgePlugin : IAsyncDisposable
{
    /// <summary>The options type bound from <c>config.json</c>, or null when the plugin has no options.</summary>
    Type? OptionsType { get; }

    Task StartAsync(IPluginContext context, object? options, CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);
}

/// <summary>
/// What the host gives a running plugin.
/// </summary>
public interface IPluginContext
{
    /// <summary>The plugin id (its folder name, normalized).</summary>
    string PluginId { get; }

    /// <summary>The plugin folder (the shadow copy actually loaded). Use it for read-only resources.</summary>
    string PluginDirectory { get; }

    ILogger Logger { get; }

    ILoggerFactory LoggerFactory { get; }

    IDeviceRegistry Devices { get; }

    /// <summary>Cancelled when the plugin is being stopped.</summary>
    CancellationToken Stopping { get; }

    /// <summary>
    /// Reports an unrecoverable error (lost connection, crashed background loop).
    /// The host restarts the plugin with exponential backoff.
    /// </summary>
    void ReportFault(Exception exception);
}
