using System.Collections.Concurrent;
using MqttBridger.Devices;

namespace MqttBridger.Host.Homie;

/// <summary>
/// A device as published by the host. Holds the plugin's definition while the plugin runs;
/// when the plugin stops it is <em>detached</em>: only plain strings (topics and payloads) remain,
/// so nothing keeps the plugin's AssemblyLoadContext alive.
/// </summary>
public sealed class DeviceRuntime : IDevice
{
    private readonly HomieDeviceRegistry _registry;
    private readonly HomieTopics _topics;
    private readonly ConcurrentDictionary<string, string> _retainedValues = new(StringComparer.Ordinal);
    private Dictionary<(string Node, string Property), IPropertyHandle> _handles = [];
    private DeviceDefinition? _definition;

    internal DeviceRuntime(HomieDeviceRegistry registry, HomieTopics topics, string owner, DeviceDefinition definition, long version)
    {
        _registry = registry;
        _topics = topics;
        _definition = definition;
        Owner = owner;
        Id = definition.Id;
        Name = definition.Name;
        Version = version;

        foreach (var node in definition.Nodes)
        {
            foreach (var property in node.Properties)
            {
                var publisher = new Publisher(this, node.Id, property.Id, property.Retained);
                _handles[(node.Id, property.Id)] = property.CreateHandle(publisher);
            }
        }
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>Plugin id, or <see cref="HomieDeviceRegistry.HostOwner"/> for the Bridger's own device.</summary>
    public string Owner { get; }

    public long Version { get; internal set; }

    public DeviceState State { get; internal set; } = DeviceState.Init;

    public bool IsDetached => _definition is null;

    public DeviceDefinition Definition =>
        _definition ?? throw new InvalidOperationException($"Device '{Id}' is detached; its plugin has stopped.");

    internal DeviceDefinition? DefinitionOrNull => _definition;

    internal string DescriptionPayload { get; set; } = string.Empty;

    internal IReadOnlyList<(string Topic, string Payload)> HomeAssistantConfigs { get; set; } = [];

    internal IReadOnlyDictionary<string, string> RetainedValues => _retainedValues;

    public IPropertyHandle Property(string nodeId, string propertyId) =>
        _handles.TryGetValue((nodeId, propertyId), out var handle)
            ? handle
            : throw new ArgumentException($"Device '{Id}' has no property '{nodeId}/{propertyId}'.");

    public IPropertyHandle<T> Property<T>(string nodeId, string propertyId) =>
        Property(nodeId, propertyId) as IPropertyHandle<T>
            ?? throw new InvalidCastException($"Property '{nodeId}/{propertyId}' of device '{Id}' is not of type {typeof(T).Name}.");

    public string? GetValue(string nodeId, string propertyId) =>
        _retainedValues.TryGetValue(_topics.Property(Id, nodeId, propertyId), out var value) ? value : null;

    public Task SetStateAsync(DeviceState state, CancellationToken cancellationToken = default) =>
        IsDetached ? Task.CompletedTask : _registry.PublishStateAsync(this, state, cancellationToken);

    public Task LogAsync(HomieLogLevel level, string message, CancellationToken cancellationToken = default) =>
        _registry.PublishLogAsync(this, level, message, cancellationToken);

    /// <summary>Drops every reference into the plugin. Values already published stay as strings.</summary>
    internal void Detach()
    {
        _definition = null;
        _handles = [];
    }

    internal void CopyValuesFrom(DeviceRuntime previous)
    {
        // $target values describe a transition of the previous instance; don't carry them over.
        foreach (var (topic, payload) in previous._retainedValues.Where(v => !v.Key.EndsWith("/$target", StringComparison.Ordinal)))
        {
            _retainedValues.TryAdd(topic, payload);
        }
    }

    internal void RemoveValue(string topic) => _retainedValues.TryRemove(topic, out _);

    private async Task PublishValueAsync(string topic, string payload, bool retained, CancellationToken cancellationToken)
    {
        if (IsDetached)
        {
            return;
        }

        if (retained)
        {
            _retainedValues[topic] = payload;
        }

        await _registry.PublishRawAsync(topic, payload, retained, cancellationToken);
    }

    private sealed class Publisher(DeviceRuntime device, string nodeId, string propertyId, bool retained) : IPropertyPublisher
    {
        public Task PublishAsync(string payload, CancellationToken cancellationToken) =>
            device.PublishValueAsync(device._topics.Property(device.Id, nodeId, propertyId), payload, retained, cancellationToken);

        public Task PublishTargetAsync(string payload, CancellationToken cancellationToken) =>
            device.PublishValueAsync(device._topics.Target(device.Id, nodeId, propertyId), payload, retained, cancellationToken);
    }
}
