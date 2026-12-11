namespace MqttBridger.Devices;

/// <summary>
/// The devices owned by one plugin. Devices can be added and removed at any time while the plugin runs;
/// the host takes care of Homie descriptions, Home Assistant discovery and command routing.
/// </summary>
public interface IDeviceRegistry
{
    IReadOnlyCollection<IDevice> Devices { get; }

    /// <summary>
    /// Registers (or replaces) a device and publishes its description. The device stays in <c>init</c>
    /// until you call <see cref="IDevice.SetStateAsync"/> with <see cref="DeviceState.Ready"/>, so you can publish initial values first.
    /// </summary>
    Task<IDevice> AddAsync(DeviceDefinition definition, CancellationToken cancellationToken = default);

    /// <summary>Removes a device and clears its retained topics.</summary>
    Task RemoveAsync(string deviceId, CancellationToken cancellationToken = default);
}

public static class DeviceRegistryExtensions
{
    /// <summary>
    /// Registers an attribute-annotated model, publishes its current values and marks it ready.
    /// </summary>
    public static async Task<ModelDevice<TModel>> AddModelAsync<TModel>(
        this IDeviceRegistry registry,
        TModel model,
        CancellationToken cancellationToken = default)
        where TModel : class
    {
        ModelDevice<TModel>? modelDevice = null;

        var definition = ModelDeviceBuilder.Build(
            model,
            (binding, value, ct) => modelDevice!.HandleSetAsync(binding, value, ct),
            out var bindings);

        modelDevice = new ModelDevice<TModel>(model, bindings);

        var device = await registry.AddAsync(definition, cancellationToken);
        modelDevice.Attach(device);

        await modelDevice.PublishChangesAsync(cancellationToken);
        await device.SetStateAsync(DeviceState.Ready, cancellationToken);
        return modelDevice;
    }
}
