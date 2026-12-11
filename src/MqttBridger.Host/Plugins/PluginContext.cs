using MqttBridger.Devices;
using MqttBridger.Plugins;

namespace MqttBridger.Host.Plugins;

internal sealed class PluginContext(
    string pluginId,
    string pluginDirectory,
    ILoggerFactory loggerFactory,
    IDeviceRegistry devices,
    CancellationToken stopping,
    Action<Exception> reportFault) : IPluginContext
{
    public string PluginId { get; } = pluginId;

    public string PluginDirectory { get; } = pluginDirectory;

    public ILogger Logger { get; } = loggerFactory.CreateLogger($"Plugin.{pluginId}");

    public ILoggerFactory LoggerFactory { get; } = loggerFactory;

    public IDeviceRegistry Devices { get; } = devices;

    public CancellationToken Stopping { get; } = stopping;

    public void ReportFault(Exception exception) => reportFault(exception);
}
