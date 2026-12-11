using System.Text.Json.Serialization;
using MqttBridger.Devices;
using MqttBridger.Host.Configuration;
using MqttBridger.Host.Homie;

namespace MqttBridger.Host.Plugins;

[JsonConverter(typeof(JsonStringEnumConverter<PluginStatus>))]
public enum PluginStatus
{
    Stopped,
    Starting,
    Running,
    Restarting,
    Failed,
}

/// <summary>
/// Supervises one plugin folder: load, start, restart with exponential backoff on faults, stop and unload.
/// All public operations are serialized.
/// </summary>
public sealed class PluginHost
{
    /// <summary>A run longer than this resets the restart counter.</summary>
    private static readonly TimeSpan StableRunTime = TimeSpan.FromMinutes(5);

    private readonly PluginOptions _options;
    private readonly PluginLoader _loader;
    private readonly HomieDeviceRegistry _registry;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private CancellationTokenSource? _lifetime;
    private Task? _supervisor;

    internal PluginHost(
        string id,
        string sourceDirectory,
        PluginOptions options,
        PluginLoader loader,
        HomieDeviceRegistry registry,
        ILoggerFactory loggerFactory)
    {
        Id = id;
        SourceDirectory = sourceDirectory;
        _options = options;
        _loader = loader;
        _registry = registry;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger($"PluginHost.{id}");
    }

    public string Id { get; }

    public string SourceDirectory { get; }

    public PluginStatus Status { get; private set; } = PluginStatus.Stopped;

    public string? LastError { get; private set; }

    public int RestartCount { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public int DeviceCount => _registry.OwnedBy(Id).Count();

    /// <summary>True when the user stopped the plugin; file changes then don't restart it.</summary>
    public bool StoppedByUser { get; private set; }

    public event Action<PluginHost>? StatusChanged;

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            StartCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops the plugin. With <paramref name="removeDevices"/> its devices disappear from MQTT; otherwise they stay as <c>init</c>.</summary>
    public async Task StopAsync(bool removeDevices, bool byUser = false)
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            StoppedByUser = byUser;

            if (removeDevices)
            {
                await _registry.RemoveOwnerAsync(Id);
            }

            SetStatus(PluginStatus.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _logger.LogInformation("Reloading plugin {PluginId}", Id);
            await StopCoreAsync();
            RestartCount = 0;
            StartCore();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void StartCore()
    {
        if (_supervisor is { IsCompleted: false })
        {
            return;
        }

        StoppedByUser = false;
        LastError = null;
        _lifetime = new CancellationTokenSource();
        var token = _lifetime.Token;
        _supervisor = Task.Run(() => SuperviseAsync(token), CancellationToken.None);
    }

    private async Task StopCoreAsync()
    {
        if (_lifetime is null || _supervisor is null)
        {
            return;
        }

        await _lifetime.CancelAsync();
        await _supervisor;

        _lifetime.Dispose();
        _lifetime = null;
        _supervisor = null;
    }

    private async Task SuperviseAsync(CancellationToken lifetime)
    {
        var attempt = 0;

        while (!lifetime.IsCancellationRequested)
        {
            var outcome = await RunOnceAsync(attempt, lifetime);

            if (outcome == RunOutcome.Cancelled)
            {
                return;
            }

            if (outcome == RunOutcome.ConfigurationError)
            {
                await _registry.DetachOwnerAsync(Id, DeviceState.Lost);
                SetStatus(PluginStatus.Failed);
                return;
            }

            if (StartedAt is { } started && DateTimeOffset.UtcNow - started > StableRunTime)
            {
                attempt = 0;
            }

            attempt++;
            RestartCount++;

            if (attempt > _options.MaxRestartAttempts)
            {
                _logger.LogError("Plugin {PluginId} failed {Attempts} times; giving up until it changes or is reloaded", Id, attempt);
                await _registry.DetachOwnerAsync(Id, DeviceState.Lost);
                SetStatus(PluginStatus.Failed);
                return;
            }

            var delay = TimeSpan.FromSeconds(Math.Min(
                _options.InitialBackoffSeconds * Math.Pow(2, attempt - 1),
                _options.MaxBackoffSeconds));

            _logger.LogWarning("Restarting plugin {PluginId} in {Delay} (attempt {Attempt}/{Max})", Id, delay, attempt, _options.MaxRestartAttempts);
            SetStatus(PluginStatus.Restarting);

            try
            {
                await Task.Delay(delay, lifetime);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private enum RunOutcome
    {
        Cancelled,
        Faulted,
        ConfigurationError,
    }

    private async Task<RunOutcome> RunOnceAsync(int attempt, CancellationToken lifetime)
    {
        LoadedPlugin? loaded = null;
        var started = false;
        using var stopping = new CancellationTokenSource();
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            SetStatus(attempt == 0 ? PluginStatus.Starting : PluginStatus.Restarting);

            loaded = _loader.Load(Id, SourceDirectory);
            var plugin = loaded.Instance!;
            var options = PluginLoader.BindOptions(plugin, SourceDirectory);

            var context = new PluginContext(
                Id,
                loaded.ShadowDirectory,
                _loggerFactory,
                new PluginDeviceRegistry(Id, _registry),
                stopping.Token,
                ex => fault.TrySetResult(ex));

            started = true;
            await plugin.StartAsync(context, options, lifetime);

            StartedAt = DateTimeOffset.UtcNow;
            LastError = null;
            SetStatus(PluginStatus.Running);
            _logger.LogInformation("Plugin {PluginId} running", Id);

            // Devices from the previous run that this run didn't register again.
            _ = RemoveOrphansLaterAsync(stopping.Token);

            var exception = await fault.Task.WaitAsync(lifetime);
            throw new PluginFaultException(exception);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return RunOutcome.Cancelled;
        }
        catch (PluginConfigurationException ex)
        {
            LastError = ex.Message;
            _logger.LogError("Plugin {PluginId} configuration error: {Message}", Id, ex.Message);
            return RunOutcome.ConfigurationError;
        }
        catch (Exception ex)
        {
            var reported = ex is PluginFaultException pfe ? pfe.InnerException! : ex;
            LastError = reported.Message;
            _logger.LogError(reported, "Plugin {PluginId} faulted", Id);
            return RunOutcome.Faulted;
        }
        finally
        {
            await StopInstanceAsync(loaded, started, stopping);
        }
    }

    private async Task StopInstanceAsync(LoadedPlugin? loaded, bool started, CancellationTokenSource stopping)
    {
        await stopping.CancelAsync();

        if (loaded?.Instance is { } plugin)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.StopTimeoutSeconds));
            try
            {
                if (started)
                {
                    await plugin.StopAsync(timeout.Token);
                }

                await plugin.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Plugin {PluginId} did not stop cleanly", Id);
            }
        }

        // Drop every reference into the plugin before unloading its context.
        await _registry.DetachOwnerAsync(Id, DeviceState.Init);

        if (loaded is not null)
        {
            var weak = loaded.Release();
            _ = _loader.VerifyUnloadAsync(Id, weak, loaded.ShadowDirectory);
        }
    }

    private async Task RemoveOrphansLaterAsync(CancellationToken runStopping)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(_options.OrphanGraceSeconds), runStopping);
            await _registry.RemoveDetachedAsync(Id, runStopping);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void SetStatus(PluginStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this);
    }

    private sealed class PluginFaultException(Exception inner) : Exception(inner.Message, inner);
}
