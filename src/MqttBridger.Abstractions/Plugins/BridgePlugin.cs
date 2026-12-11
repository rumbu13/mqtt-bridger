using Microsoft.Extensions.Logging;
using MqttBridger.Devices;

namespace MqttBridger.Plugins;

/// <summary>
/// Base class for plugins with typed options. <typeparamref name="TOptions"/> is bound from <c>config.json</c>
/// and validated with DataAnnotations before <see cref="OnStartAsync"/> runs.
/// </summary>
public abstract class BridgePlugin<TOptions> : IBridgePlugin
    where TOptions : class, new()
{
    private IPluginContext? _context;
    private TOptions? _options;
    private readonly List<Task> _backgroundTasks = [];

    public virtual Type? OptionsType => typeof(TOptions);

    protected IPluginContext Context => _context ?? throw new InvalidOperationException("The plugin has not been started.");

    protected TOptions Options => _options ?? throw new InvalidOperationException("The plugin has not been started.");

    protected ILogger Logger => Context.Logger;

    protected IDeviceRegistry Devices => Context.Devices;

    async Task IBridgePlugin.StartAsync(IPluginContext context, object? options, CancellationToken cancellationToken)
    {
        _context = context;
        _options = options as TOptions ?? new TOptions();
        await OnStartAsync(cancellationToken);
    }

    async Task IBridgePlugin.StopAsync(CancellationToken cancellationToken)
    {
        await OnStopAsync(cancellationToken);

        // Background loops observe Context.Stopping, which the host has already cancelled.
        try
        {
            await Task.WhenAll(_backgroundTasks).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Create devices and start talking to the bridged system.</summary>
    protected abstract Task OnStartAsync(CancellationToken cancellationToken);

    /// <summary>Close connections. Devices are cleaned up by the host.</summary>
    protected virtual Task OnStopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Runs a background loop until the plugin stops. An unhandled exception is reported as a fault,
    /// which makes the host restart the plugin.
    /// </summary>
    protected void RunInBackground(Func<CancellationToken, Task> loop)
    {
        var stopping = Context.Stopping;

        _backgroundTasks.Add(Task.Run(async () =>
        {
            try
            {
                await loop(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Context.ReportFault(ex);
            }
        }, CancellationToken.None));
    }

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Base class for plugins without options.
/// </summary>
public abstract class BridgePlugin : BridgePlugin<BridgePlugin.NoOptions>
{
    public override Type? OptionsType => null;

    public sealed class NoOptions;
}
