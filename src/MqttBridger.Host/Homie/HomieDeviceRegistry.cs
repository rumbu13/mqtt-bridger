using System.Collections.Concurrent;
using MqttBridger.Devices;
using MqttBridger.Host.HomeAssistant;
using MqttBridger.Host.Mqtt;

namespace MqttBridger.Host.Homie;

public enum SetOutcome
{
    Accepted,
    UnknownProperty,
    NotSettable,
    InvalidPayload,
    Failed,
}

public sealed record SetResult(SetOutcome Outcome, string? Error = null);

/// <summary>
/// Every device the host publishes, from all plugins plus the Bridger's own root device.
/// Owns the Homie 5 topic tree: descriptions, states, values, Home Assistant discovery and <c>/set</c> routing.
/// </summary>
public sealed class HomieDeviceRegistry
{
    public const string HostOwner = "$host";

    private static readonly TimeSpan SetTimeout = TimeSpan.FromSeconds(30);

    private readonly IMqttTransport _mqtt;
    private readonly HomieTopics _topics;
    private readonly HomeAssistantDiscovery _homeAssistant;
    private readonly ILogger<HomieDeviceRegistry> _logger;
    private readonly ConcurrentDictionary<string, DeviceRuntime> _devices = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _structureLock = new(1, 1);
    private long _lastVersion;

    public HomieDeviceRegistry(
        IMqttTransport mqtt,
        HomieTopics topics,
        HomeAssistantDiscovery homeAssistant,
        ILogger<HomieDeviceRegistry> logger)
    {
        _mqtt = mqtt;
        _topics = topics;
        _homeAssistant = homeAssistant;
        _logger = logger;

        _mqtt.Connected += RepublishAllAsync;
        _mqtt.MessageReceived += OnMessageAsync;
    }

    /// <summary>Raised after a device is added, replaced or removed.</summary>
    public event Action? DevicesChanged;

    public IReadOnlyCollection<DeviceRuntime> Devices => _devices.Values.ToArray();

    public DeviceRuntime? Find(string deviceId) => _devices.GetValueOrDefault(deviceId);

    public IEnumerable<DeviceRuntime> OwnedBy(string owner) => _devices.Values.Where(d => d.Owner == owner);

    public Task StartAsync(CancellationToken cancellationToken) => _mqtt.SubscribeAsync(_topics.SetFilter, cancellationToken);

    /// <summary>Registers or replaces a device. A replaced device keeps its last values; topics no longer defined are cleared.</summary>
    public async Task<DeviceRuntime> RegisterAsync(string owner, DeviceDefinition definition, CancellationToken cancellationToken = default)
    {
        await _structureLock.WaitAsync(cancellationToken);
        try
        {
            var isRoot = definition.Id == _topics.RootDeviceId;
            if (isRoot != (owner == HostOwner))
            {
                throw new InvalidOperationException($"Device id '{definition.Id}' is reserved for the Bridger itself.");
            }

            var previous = _devices.GetValueOrDefault(definition.Id);
            if (previous is not null && previous.Owner != owner)
            {
                throw new InvalidOperationException($"Device '{definition.Id}' is already owned by plugin '{previous.Owner}'.");
            }

            var runtime = new DeviceRuntime(this, _topics, owner, definition, NextVersion());
            runtime.HomeAssistantConfigs = _homeAssistant.BuildConfigs(definition);

            if (previous is not null)
            {
                runtime.CopyValuesFrom(previous);

                // The Bridger's own device keeps its state across description updates.
                if (isRoot)
                {
                    runtime.State = previous.State;
                }

                previous.Detach();
            }

            _devices[definition.Id] = runtime;

            runtime.DescriptionPayload = BuildDescription(runtime);
            if (previous is not null)
            {
                await ClearStaleTopicsAsync(previous, runtime, cancellationToken);
            }

            await PublishDeviceAsync(runtime, cancellationToken);

            if (!isRoot && previous is null)
            {
                await RefreshRootDescriptionAsync(cancellationToken);
            }
        }
        finally
        {
            _structureLock.Release();
        }

        _logger.LogInformation("Device {DeviceId} registered by {Owner}", definition.Id, owner);
        DevicesChanged?.Invoke();
        return _devices[definition.Id];
    }

    public async Task RemoveAsync(string deviceId, string owner, CancellationToken cancellationToken = default)
    {
        await _structureLock.WaitAsync(cancellationToken);
        try
        {
            if (!_devices.TryGetValue(deviceId, out var runtime) || runtime.Owner != owner)
            {
                return;
            }

            await RemoveCoreAsync(runtime, cancellationToken);
            await RefreshRootDescriptionAsync(cancellationToken);
        }
        finally
        {
            _structureLock.Release();
        }

        DevicesChanged?.Invoke();
    }

    /// <summary>Removes every device of a plugin (plugin unloaded or deleted).</summary>
    public Task RemoveOwnerAsync(string owner, CancellationToken cancellationToken = default) =>
        RemoveWhereAsync(d => d.Owner == owner, cancellationToken);

    /// <summary>Removes devices a reloaded plugin did not register again.</summary>
    public Task RemoveDetachedAsync(string owner, CancellationToken cancellationToken = default) =>
        RemoveWhereAsync(d => d.Owner == owner && d.IsDetached, cancellationToken);

    /// <summary>
    /// The plugin stopped: drop all references into it and publish <paramref name="state"/>.
    /// The devices stay visible (retained) so a quick reload doesn't make Home Assistant forget them.
    /// </summary>
    public async Task DetachOwnerAsync(string owner, DeviceState state, CancellationToken cancellationToken = default)
    {
        foreach (var runtime in OwnedBy(owner).ToArray())
        {
            runtime.Detach();
            runtime.State = state;
            await PublishRawAsync(_topics.State(runtime.Id), state.ToWire(), retain: true, cancellationToken);
        }

        DevicesChanged?.Invoke();
    }

    /// <summary>Graceful shutdown: every device goes to <c>disconnected</c>, children first.</summary>
    public async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        foreach (var runtime in _devices.Values.OrderBy(d => d.Owner == HostOwner))
        {
            runtime.State = DeviceState.Disconnected;
            await PublishRawAsync(_topics.State(runtime.Id), DeviceState.Disconnected.ToWire(), retain: true, cancellationToken);
        }
    }

    /// <summary>Applies a command from the REST API through the same path as an MQTT <c>/set</c>.</summary>
    public async Task<SetResult> SetAsync(string deviceId, string nodeId, string propertyId, string payload, CancellationToken cancellationToken)
    {
        if (!TryPrepareSet(deviceId, nodeId, propertyId, payload, out var runtime, out var definition, out var value, out var result))
        {
            return result;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SetTimeout);
            await definition.InvokeSetAsync(value, runtime.Property(nodeId, propertyId), timeout.Token);
            return new SetResult(SetOutcome.Accepted);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Set {Device}/{Node}/{Property} failed", deviceId, nodeId, propertyId);
            return new SetResult(SetOutcome.Failed, ex.Message);
        }
    }

    internal Task PublishRawAsync(string topic, string payload, bool retain, CancellationToken cancellationToken) =>
        _mqtt.PublishAsync(topic, payload, retain, cancellationToken);

    internal async Task PublishStateAsync(DeviceRuntime runtime, DeviceState state, CancellationToken cancellationToken)
    {
        runtime.State = state;
        await PublishRawAsync(_topics.State(runtime.Id), state.ToWire(), retain: true, cancellationToken);
        DevicesChanged?.Invoke();
    }

    internal Task PublishLogAsync(DeviceRuntime runtime, HomieLogLevel level, string message, CancellationToken cancellationToken) =>
        PublishRawAsync(_topics.Log(runtime.Id, level), message, retain: false, cancellationToken);

    private async Task OnMessageAsync(string topic, string payload)
    {
        if (!_topics.TryParseSet(topic, out var deviceId, out var nodeId, out var propertyId))
        {
            return;
        }

        if (!TryPrepareSet(deviceId, nodeId, propertyId, payload, out var runtime, out var definition, out var value, out var result))
        {
            if (result.Outcome == SetOutcome.InvalidPayload && runtime is not null)
            {
                await runtime.LogAsync(HomieLogLevel.Warn, $"Rejected set on {nodeId}/{propertyId}: {result.Error}");
            }

            _logger.LogDebug("Ignored {Topic}: {Outcome} {Error}", topic, result.Outcome, result.Error);
            return;
        }

        // Don't block the MQTT receive loop while the plugin talks to its device.
        _ = Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(SetTimeout);
            try
            {
                await definition.InvokeSetAsync(value, runtime.Property(nodeId, propertyId), timeout.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Set {Device}/{Node}/{Property} failed", deviceId, nodeId, propertyId);
                await runtime.LogAsync(HomieLogLevel.Error, $"Set on {nodeId}/{propertyId} failed: {ex.Message}");
            }
        });
    }

    private bool TryPrepareSet(
        string deviceId,
        string nodeId,
        string propertyId,
        string payload,
        out DeviceRuntime runtime,
        out PropertyDefinition definition,
        out object? value,
        out SetResult result)
    {
        runtime = null!;
        definition = null!;
        value = null;

        if (!_devices.TryGetValue(deviceId, out var found) || found.DefinitionOrNull?.FindProperty(nodeId, propertyId) is not { } property)
        {
            result = new SetResult(SetOutcome.UnknownProperty);
            return false;
        }

        runtime = found;
        definition = property;

        if (!property.Settable)
        {
            result = new SetResult(SetOutcome.NotSettable);
            return false;
        }

        if (!property.TryParse(payload, out value, out var error))
        {
            result = new SetResult(SetOutcome.InvalidPayload, error);
            return false;
        }

        result = new SetResult(SetOutcome.Accepted);
        return true;
    }

    private async Task RemoveWhereAsync(Func<DeviceRuntime, bool> predicate, CancellationToken cancellationToken)
    {
        var removed = false;

        await _structureLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var runtime in _devices.Values.Where(predicate).ToArray())
            {
                await RemoveCoreAsync(runtime, cancellationToken);
                removed = true;
            }

            if (removed)
            {
                await RefreshRootDescriptionAsync(cancellationToken);
            }
        }
        finally
        {
            _structureLock.Release();
        }

        if (removed)
        {
            DevicesChanged?.Invoke();
        }
    }

    private async Task RemoveCoreAsync(DeviceRuntime runtime, CancellationToken cancellationToken)
    {
        _devices.TryRemove(runtime.Id, out _);
        runtime.Detach();

        // An empty retained message deletes the retained topic on the broker.
        foreach (var topic in runtime.RetainedValues.Keys)
        {
            await PublishRawAsync(topic, string.Empty, retain: true, cancellationToken);
        }

        foreach (var (topic, _) in runtime.HomeAssistantConfigs)
        {
            await PublishRawAsync(topic, string.Empty, retain: true, cancellationToken);
        }

        await PublishRawAsync(_topics.Description(runtime.Id), string.Empty, retain: true, cancellationToken);
        await PublishRawAsync(_topics.State(runtime.Id), string.Empty, retain: true, cancellationToken);

        _logger.LogInformation("Device {DeviceId} removed", runtime.Id);
    }

    private async Task ClearStaleTopicsAsync(DeviceRuntime previous, DeviceRuntime current, CancellationToken cancellationToken)
    {
        var definition = current.Definition;
        var valid = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in definition.Nodes)
        {
            foreach (var property in node.Properties)
            {
                valid.Add(_topics.Property(definition.Id, node.Id, property.Id));
                valid.Add(_topics.Target(definition.Id, node.Id, property.Id));
            }
        }

        foreach (var topic in current.RetainedValues.Keys.Where(t => !valid.Contains(t)).ToArray())
        {
            current.RemoveValue(topic);
            await PublishRawAsync(topic, string.Empty, retain: true, cancellationToken);
        }

        var currentConfigs = current.HomeAssistantConfigs.Select(c => c.Topic).ToHashSet(StringComparer.Ordinal);
        foreach (var (topic, _) in previous.HomeAssistantConfigs.Where(c => !currentConfigs.Contains(c.Topic)))
        {
            await PublishRawAsync(topic, string.Empty, retain: true, cancellationToken);
        }
    }

    private async Task RefreshRootDescriptionAsync(CancellationToken cancellationToken)
    {
        if (_devices.GetValueOrDefault(_topics.RootDeviceId) is not { IsDetached: false } root)
        {
            return;
        }

        root.Version = NextVersion();
        root.DescriptionPayload = BuildDescription(root);
        await PublishRawAsync(_topics.Description(root.Id), root.DescriptionPayload, retain: true, cancellationToken);
    }

    private string BuildDescription(DeviceRuntime runtime)
    {
        var children = runtime.Id == _topics.RootDeviceId
            ? _devices.Keys.Where(id => id != _topics.RootDeviceId)
            : null;

        return _topics.BuildDescription(runtime.Definition, runtime.Version, children);
    }

    /// <summary>Description, discovery, values, then state — the order Homie 5 controllers expect.</summary>
    private async Task PublishDeviceAsync(DeviceRuntime runtime, CancellationToken cancellationToken)
    {
        if (runtime.State != DeviceState.Ready)
        {
            await PublishRawAsync(_topics.State(runtime.Id), runtime.State.ToWire(), retain: true, cancellationToken);
        }

        await PublishRawAsync(_topics.Description(runtime.Id), runtime.DescriptionPayload, retain: true, cancellationToken);

        foreach (var (topic, payload) in runtime.HomeAssistantConfigs)
        {
            await PublishRawAsync(topic, payload, retain: true, cancellationToken);
        }

        foreach (var (topic, payload) in runtime.RetainedValues)
        {
            await PublishRawAsync(topic, payload, retain: true, cancellationToken);
        }

        if (runtime.State == DeviceState.Ready)
        {
            await PublishRawAsync(_topics.State(runtime.Id), runtime.State.ToWire(), retain: true, cancellationToken);
        }
    }

    private async Task RepublishAllAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Republishing {Count} devices", _devices.Count);

        foreach (var runtime in _devices.Values.OrderByDescending(d => d.Owner == HostOwner))
        {
            await PublishDeviceAsync(runtime, cancellationToken);
        }
    }

    private long NextVersion()
    {
        // Homie 5 only requires the version to change; a millisecond timestamp also survives restarts.
        var candidate = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        while (true)
        {
            var last = Interlocked.Read(ref _lastVersion);
            var next = Math.Max(candidate, last + 1);
            if (Interlocked.CompareExchange(ref _lastVersion, next, last) == last)
            {
                return next;
            }
        }
    }
}
