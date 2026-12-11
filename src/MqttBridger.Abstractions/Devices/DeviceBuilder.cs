namespace MqttBridger.Devices;

/// <summary>
/// Fluent builder for <see cref="DeviceDefinition"/>.
/// </summary>
/// <example>
/// <code>
/// var definition = DeviceBuilder.Create("thermostat-1", "Living room")
///     .Node("climate", "Climate", node => node
///         .Property&lt;double&gt;("temperature", p => p.Name("Temperature").Unit("°C"))
///         .Property&lt;double&gt;("setpoint", p => p.Unit("°C").Range(5, 30, 0.5).OnSet(HandleSetpointAsync)))
///     .Build();
/// </code>
/// </example>
public sealed class DeviceBuilder
{
    private readonly string _id;
    private readonly string _name;
    private readonly List<NodeDefinition> _nodes = [];
    private string? _type;
    private string? _manufacturer;
    private string? _model;

    private DeviceBuilder(string id, string name)
    {
        _id = HomieId.EnsureValid(id, "device");
        _name = name;
    }

    public static DeviceBuilder Create(string id, string name) => new(id, name);

    public DeviceBuilder Type(string type)
    {
        _type = type;
        return this;
    }

    public DeviceBuilder Manufacturer(string manufacturer)
    {
        _manufacturer = manufacturer;
        return this;
    }

    public DeviceBuilder Model(string model)
    {
        _model = model;
        return this;
    }

    public DeviceBuilder Node(string id, string name, Action<NodeBuilder> configure) => Node(id, name, type: null, configure);

    public DeviceBuilder Node(string id, string name, string? type, Action<NodeBuilder> configure)
    {
        if (_nodes.Any(n => n.Id == id))
        {
            throw new ArgumentException($"Node '{id}' is already defined on device '{_id}'.", nameof(id));
        }

        var builder = new NodeBuilder(id, name, type);
        configure(builder);
        _nodes.Add(builder.Build());
        return this;
    }

    internal DeviceBuilder Node(NodeDefinition node)
    {
        _nodes.Add(node);
        return this;
    }

    public DeviceDefinition Build() => new(_id, _name, _type, _manufacturer, _model, _nodes.ToArray());
}

public sealed class NodeBuilder
{
    private readonly string _id;
    private readonly string _name;
    private readonly string? _type;
    private readonly List<PropertyDefinition> _properties = [];

    internal NodeBuilder(string id, string name, string? type)
    {
        _id = HomieId.EnsureValid(id, "node");
        _name = name;
        _type = type;
    }

    public NodeBuilder Property<T>(string id, Action<PropertyBuilder<T>>? configure = null)
    {
        if (_properties.Any(p => p.Id == id))
        {
            throw new ArgumentException($"Property '{id}' is already defined on node '{_id}'.", nameof(id));
        }

        var builder = new PropertyBuilder<T>(id);
        configure?.Invoke(builder);
        _properties.Add(builder.Definition);
        return this;
    }

    internal NodeBuilder Property(PropertyDefinition definition)
    {
        _properties.Add(definition);
        return this;
    }

    internal NodeDefinition Build() => new(_id, _name, _type, _properties.ToArray());
}

public sealed class PropertyBuilder<T>
{
    internal PropertyBuilder(string id)
    {
        Definition = new PropertyDefinition<T>(id);
    }

    internal PropertyDefinition<T> Definition { get; }

    public PropertyBuilder<T> Name(string name)
    {
        Definition.Name = name;
        return this;
    }

    public PropertyBuilder<T> Unit(string unit)
    {
        Definition.Unit = unit;
        return this;
    }

    /// <summary>Sets the raw Homie format string.</summary>
    public PropertyBuilder<T> Format(string format)
    {
        Definition.Format = format;
        return this;
    }

    /// <summary>Numeric range (<c>min:max[:step]</c>). Out-of-range sets are rejected, values are rounded to the step.</summary>
    public PropertyBuilder<T> Range(double? min, double? max, double? step = null)
    {
        Definition.Format = HomieValues.RangeFormat(min, max, step);
        return this;
    }

    /// <summary>Turns a string property into a Homie enum with the given values.</summary>
    public PropertyBuilder<T> Enum(params string[] values)
    {
        if (typeof(T) != typeof(string))
        {
            throw new InvalidOperationException("Enum(...) is only valid for string properties; CLR enums are mapped automatically.");
        }

        Definition.Datatype = HomieDatatype.Enum;
        Definition.Format = string.Join(',', values);
        return this;
    }

    /// <summary>Non-retained properties are events: published once, not replayed to new subscribers.</summary>
    public PropertyBuilder<T> NotRetained()
    {
        Definition.Retained = false;
        return this;
    }

    public PropertyBuilder<T> HomeAssistant(HomeAssistantHints hints)
    {
        Definition.HomeAssistant = hints;
        return this;
    }

    /// <summary>
    /// Makes the property settable. The host validates the payload before calling the handler.
    /// The handler is responsible for publishing the resulting actual value through <see cref="SetRequest{T}.Property"/>.
    /// </summary>
    public PropertyBuilder<T> OnSet(Func<SetRequest<T>, CancellationToken, Task> handler)
    {
        Definition.SetHandler = (value, handle, ct) => handler(new SetRequest<T>((T)value!, (IPropertyHandle<T>)handle), ct);
        return this;
    }
}
