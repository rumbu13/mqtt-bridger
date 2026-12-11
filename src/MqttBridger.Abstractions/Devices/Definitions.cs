namespace MqttBridger.Devices;

/// <summary>
/// Immutable description of a Homie device, produced by <see cref="DeviceBuilder"/> or <see cref="ModelDeviceBuilder"/>.
/// </summary>
public sealed class DeviceDefinition
{
    internal DeviceDefinition(string id, string name, string? type, string? manufacturer, string? model, IReadOnlyList<NodeDefinition> nodes)
    {
        Id = id;
        Name = name;
        Type = type;
        Manufacturer = manufacturer;
        Model = model;
        Nodes = nodes;
    }

    public string Id { get; }

    public string Name { get; }

    public string? Type { get; }

    /// <summary>Not part of Homie; used for Home Assistant device info.</summary>
    public string? Manufacturer { get; }

    /// <summary>Not part of Homie; used for Home Assistant device info.</summary>
    public string? Model { get; }

    public IReadOnlyList<NodeDefinition> Nodes { get; }

    public PropertyDefinition? FindProperty(string nodeId, string propertyId) =>
        Nodes.FirstOrDefault(n => n.Id == nodeId)?.Properties.FirstOrDefault(p => p.Id == propertyId);
}

public sealed class NodeDefinition
{
    internal NodeDefinition(string id, string name, string? type, IReadOnlyList<PropertyDefinition> properties)
    {
        Id = id;
        Name = name;
        Type = type;
        Properties = properties;
    }

    public string Id { get; }

    public string Name { get; }

    public string? Type { get; }

    public IReadOnlyList<PropertyDefinition> Properties { get; }
}

/// <summary>
/// Optional hints that refine the Home Assistant discovery config derived from a property.
/// </summary>
public sealed record HomeAssistantHints
{
    /// <summary>Overrides the derived component (sensor, binary_sensor, switch, number, select, text, ...).</summary>
    public string? Component { get; init; }

    public string? DeviceClass { get; init; }

    public string? StateClass { get; init; }

    public string? Icon { get; init; }

    public string? EntityCategory { get; init; }

    /// <summary>Set to false to keep this property out of Home Assistant.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>
/// A Homie property. The generic subclass <see cref="PropertyDefinition{T}"/> carries the CLR type.
/// </summary>
public abstract class PropertyDefinition
{
    private protected PropertyDefinition(string id, Type clrType)
    {
        Id = HomieId.EnsureValid(id, "property");
        ClrType = clrType;
        Name = id;
        Datatype = HomieValues.InferDatatype(clrType);

        var underlying = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (underlying.IsEnum)
        {
            Format = HomieValues.EnumFormat(underlying);
        }
    }

    public string Id { get; }

    public Type ClrType { get; }

    public string Name { get; internal set; }

    public HomieDatatype Datatype { get; internal set; }

    public string? Format { get; internal set; }

    public bool Retained { get; internal set; } = true;

    public string? Unit { get; internal set; }

    public HomeAssistantHints? HomeAssistant { get; internal set; }

    public bool Settable => SetHandler is not null;

    internal Func<object?, IPropertyHandle, CancellationToken, Task>? SetHandler { get; set; }

    public string FormatValue(object? value) => HomieValues.Format(value);

    public bool TryParse(string payload, out object? value, out string? error) =>
        HomieValues.TryParse(payload, ClrType, Datatype, Format, out value, out error);

    /// <summary>Called by the host: creates the typed handle plugins use to publish values.</summary>
    public abstract IPropertyHandle CreateHandle(IPropertyPublisher publisher);

    /// <summary>Called by the host after the payload has been parsed and validated.</summary>
    public Task InvokeSetAsync(object? value, IPropertyHandle handle, CancellationToken cancellationToken) =>
        SetHandler is null ? Task.CompletedTask : SetHandler(value, handle, cancellationToken);
}

public sealed class PropertyDefinition<T> : PropertyDefinition
{
    internal PropertyDefinition(string id)
        : base(id, typeof(T))
    {
    }

    public override IPropertyHandle CreateHandle(IPropertyPublisher publisher) => new PropertyHandle<T>(this, publisher);
}
