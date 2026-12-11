namespace MqttBridger.Devices;

/// <summary>
/// Marks a class as a Homie device model. Its nodes are properties marked with <see cref="HomieNodeAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class HomieDeviceAttribute(string id) : Attribute
{
    public string Id { get; } = id;

    public string? Name { get; init; }

    public string? Type { get; init; }

    public string? Manufacturer { get; init; }

    public string? Model { get; init; }
}

/// <summary>
/// Marks a property of a device model as a Homie node. The property's type holds <see cref="HomiePropertyAttribute"/> members.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class HomieNodeAttribute(string? id = null) : Attribute
{
    public string? Id { get; } = id;

    public string? Name { get; init; }

    public string? Type { get; init; }
}

/// <summary>
/// Marks a property of a node class as a Homie property.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class HomiePropertyAttribute(string? id = null) : Attribute
{
    public string? Id { get; } = id;

    public string? Name { get; init; }

    public string? Unit { get; init; }

    /// <summary>Raw Homie format, e.g. <c>0:100</c> or <c>off,heat,cool</c>.</summary>
    public string? Format { get; init; }

    public bool Settable { get; init; }

    public bool Retained { get; init; } = true;

    public string? HaComponent { get; init; }

    public string? HaDeviceClass { get; init; }

    public string? HaStateClass { get; init; }

    public string? HaIcon { get; init; }
}

/// <summary>
/// Optionally implemented by a device model to react to commands.
/// Without it, an incoming set simply assigns the value to the model property and publishes it.
/// </summary>
public interface IModelSetHandler
{
    /// <summary>
    /// Called before the value is assigned. Return true to assign and publish it,
    /// false if you applied it yourself (or rejected it) and will publish the actual state.
    /// </summary>
    ValueTask<bool> OnSetAsync(string nodeId, string propertyId, object? value, CancellationToken cancellationToken);
}
