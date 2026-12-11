namespace MqttBridger.Devices;

/// <summary>
/// A device registered with the host. Use it to publish property values, state and log messages.
/// </summary>
public interface IDevice
{
    string Id { get; }

    DeviceDefinition Definition { get; }

    /// <summary>Gets the typed handle of a property. Throws if it doesn't exist or <typeparamref name="T"/> doesn't match.</summary>
    IPropertyHandle<T> Property<T>(string nodeId, string propertyId);

    IPropertyHandle Property(string nodeId, string propertyId);

    Task SetStateAsync(DeviceState state, CancellationToken cancellationToken = default);

    Task LogAsync(HomieLogLevel level, string message, CancellationToken cancellationToken = default);
}

public interface IPropertyHandle
{
    PropertyDefinition Definition { get; }

    /// <summary>The last value published through this handle, or null.</summary>
    object? LastValue { get; }

    Task PublishValueAsync(object? value, CancellationToken cancellationToken = default);
}

public interface IPropertyHandle<T> : IPropertyHandle
{
    /// <summary>Publishes the actual value of the property.</summary>
    Task PublishAsync(T value, CancellationToken cancellationToken = default);

    /// <summary>Publishes <c>$target</c>: the value the device is moving towards (optional in Homie 5).</summary>
    Task PublishTargetAsync(T value, CancellationToken cancellationToken = default);
}

/// <summary>
/// Implemented by the host: writes a formatted payload to MQTT.
/// </summary>
public interface IPropertyPublisher
{
    Task PublishAsync(string payload, CancellationToken cancellationToken);

    Task PublishTargetAsync(string payload, CancellationToken cancellationToken);
}

/// <summary>
/// A validated command received on a settable property's <c>/set</c> topic.
/// </summary>
public sealed record SetRequest<T>(T Value, IPropertyHandle<T> Property);

internal sealed class PropertyHandle<T>(PropertyDefinition<T> definition, IPropertyPublisher publisher) : IPropertyHandle<T>
{
    public PropertyDefinition Definition => definition;

    public object? LastValue { get; private set; }

    public Task PublishAsync(T value, CancellationToken cancellationToken = default)
    {
        LastValue = value;
        return publisher.PublishAsync(definition.FormatValue(value), cancellationToken);
    }

    public Task PublishTargetAsync(T value, CancellationToken cancellationToken = default) =>
        publisher.PublishTargetAsync(definition.FormatValue(value), cancellationToken);

    public Task PublishValueAsync(object? value, CancellationToken cancellationToken = default) =>
        PublishAsync((T)value!, cancellationToken);
}
