using MqttBridger.Devices;

namespace MqttBridger.Host.Homie;

/// <summary>
/// The <see cref="IDeviceRegistry"/> a plugin sees: the shared registry, scoped to the plugin's own devices.
/// </summary>
internal sealed class PluginDeviceRegistry(string owner, HomieDeviceRegistry registry) : IDeviceRegistry
{
    public IReadOnlyCollection<IDevice> Devices =>
        registry.OwnedBy(owner).Where(d => !d.IsDetached).ToArray();

    public async Task<IDevice> AddAsync(DeviceDefinition definition, CancellationToken cancellationToken = default) =>
        await registry.RegisterAsync(owner, definition, cancellationToken);

    public Task RemoveAsync(string deviceId, CancellationToken cancellationToken = default) =>
        registry.RemoveAsync(deviceId, owner, cancellationToken);
}
