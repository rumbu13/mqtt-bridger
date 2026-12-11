using System.Reflection;

namespace MqttBridger.Devices;

/// <summary>
/// Builds a <see cref="DeviceDefinition"/> from an attribute-annotated model. The result is the same
/// as hand-writing the <see cref="DeviceBuilder"/> calls.
/// </summary>
public static class ModelDeviceBuilder
{
    internal sealed record Binding(string NodeId, PropertyDefinition Definition, object NodeInstance, PropertyInfo Member);

    public static DeviceDefinition Build(object model) => Build(model, onSet: null, out _);

    internal static DeviceDefinition Build(
        object model,
        Func<Binding, object?, CancellationToken, Task>? onSet,
        out IReadOnlyList<Binding> bindings)
    {
        var modelType = model.GetType();
        var deviceAttribute = modelType.GetCustomAttribute<HomieDeviceAttribute>()
            ?? throw new InvalidOperationException($"{modelType.Name} is missing [HomieDevice].");

        var builder = DeviceBuilder.Create(deviceAttribute.Id, deviceAttribute.Name ?? modelType.Name);
        if (deviceAttribute.Type is not null)
        {
            builder.Type(deviceAttribute.Type);
        }

        if (deviceAttribute.Manufacturer is not null)
        {
            builder.Manufacturer(deviceAttribute.Manufacturer);
        }

        if (deviceAttribute.Model is not null)
        {
            builder.Model(deviceAttribute.Model);
        }

        var allBindings = new List<Binding>();

        foreach (var nodeMember in modelType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var nodeAttribute = nodeMember.GetCustomAttribute<HomieNodeAttribute>();
            if (nodeAttribute is null)
            {
                continue;
            }

            var nodeInstance = nodeMember.GetValue(model)
                ?? throw new InvalidOperationException($"Node {modelType.Name}.{nodeMember.Name} is null; initialize it.");

            var nodeId = nodeAttribute.Id ?? HomieId.Normalize(nodeMember.Name);
            var nodeBuilder = new NodeBuilder(nodeId, nodeAttribute.Name ?? nodeMember.Name, nodeAttribute.Type);

            foreach (var member in nodeInstance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var attribute = member.GetCustomAttribute<HomiePropertyAttribute>();
                if (attribute is null)
                {
                    continue;
                }

                var definition = CreateDefinition(attribute, member);
                var binding = new Binding(nodeId, definition, nodeInstance, member);

                if (attribute.Settable)
                {
                    if (!member.CanWrite)
                    {
                        throw new InvalidOperationException($"Settable property {member.Name} needs a public setter.");
                    }

                    definition.SetHandler = onSet is null
                        ? (value, _, _) => { member.SetValue(nodeInstance, value); return Task.CompletedTask; }
                        : (value, _, ct) => onSet(binding, value, ct);
                }

                nodeBuilder.Property(definition);
                allBindings.Add(binding);
            }

            builder.Node(nodeBuilder.Build());
        }

        bindings = allBindings;
        return builder.Build();
    }

    private static PropertyDefinition CreateDefinition(HomiePropertyAttribute attribute, PropertyInfo member)
    {
        var id = attribute.Id ?? HomieId.Normalize(member.Name);
        var definitionType = typeof(PropertyDefinition<>).MakeGenericType(member.PropertyType);
        var definition = (PropertyDefinition)Activator.CreateInstance(
            definitionType,
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [id],
            culture: null)!;

        definition.Name = attribute.Name ?? member.Name;
        definition.Unit = attribute.Unit;
        definition.Retained = attribute.Retained;

        if (attribute.Format is not null)
        {
            definition.Format = attribute.Format;
            if (member.PropertyType == typeof(string) && attribute.Format.Contains(','))
            {
                definition.Datatype = HomieDatatype.Enum;
            }
        }

        if (attribute.HaComponent is not null || attribute.HaDeviceClass is not null
            || attribute.HaStateClass is not null || attribute.HaIcon is not null)
        {
            definition.HomeAssistant = new HomeAssistantHints
            {
                Component = attribute.HaComponent,
                DeviceClass = attribute.HaDeviceClass,
                StateClass = attribute.HaStateClass,
                Icon = attribute.HaIcon,
            };
        }

        return definition;
    }
}

/// <summary>
/// A registered attribute-based device. Change the model, then call <see cref="PublishChangesAsync"/>.
/// </summary>
public sealed class ModelDevice<TModel>
    where TModel : class
{
    private readonly IReadOnlyList<ModelDeviceBuilder.Binding> _bindings;
    private readonly Dictionary<PropertyDefinition, string> _published = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IDevice? _device;

    internal ModelDevice(TModel model, IReadOnlyList<ModelDeviceBuilder.Binding> bindings)
    {
        Model = model;
        _bindings = bindings;
    }

    public TModel Model { get; }

    public IDevice Device => _device ?? throw new InvalidOperationException("Device is not registered yet.");

    internal void Attach(IDevice device) => _device = device;

    /// <summary>Publishes every model property whose formatted value changed since the last publish.</summary>
    public async Task PublishChangesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var binding in _bindings)
            {
                var value = binding.Member.GetValue(binding.NodeInstance);
                var payload = binding.Definition.FormatValue(value);

                if (_published.TryGetValue(binding.Definition, out var previous) && previous == payload)
                {
                    continue;
                }

                await Device.Property(binding.NodeId, binding.Definition.Id).PublishValueAsync(value, cancellationToken);
                _published[binding.Definition] = payload;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task HandleSetAsync(ModelDeviceBuilder.Binding binding, object? value, CancellationToken cancellationToken)
    {
        var assign = Model is not IModelSetHandler handler
            || await handler.OnSetAsync(binding.NodeId, binding.Definition.Id, value, cancellationToken);

        if (assign)
        {
            binding.Member.SetValue(binding.NodeInstance, value);
        }

        await PublishChangesAsync(cancellationToken);
    }
}
