using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using MqttBridger.Devices;
using MqttBridger.Host.Configuration;
using MqttBridger.Host.Homie;

namespace MqttBridger.Host.Plugins;

/// <summary>
/// Watches the plugins folder and keeps one <see cref="PluginHost"/> per plugin subfolder.
/// Adding a folder loads it, changing any file in it (including <c>config.json</c>) reloads it,
/// deleting it unloads it. Folders starting with <c>_</c> or <c>.</c> are ignored.
/// </summary>
public sealed class PluginManager : BackgroundService
{
    private readonly PluginOptions _options;
    private readonly HomieDeviceRegistry _registry;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<PluginManager> _logger;
    private readonly PluginLoader _loader;
    private readonly ConcurrentDictionary<string, PluginHost> _plugins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reconcileLock = new(1, 1);
    private FileSystemWatcher? _watcher;

    public PluginManager(
        IOptions<BridgerOptions> options,
        IHostEnvironment environment,
        HomieDeviceRegistry registry,
        ILoggerFactory loggerFactory)
    {
        _options = options.Value.Plugins;
        _registry = registry;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<PluginManager>();

        PluginsDirectory = Path.GetFullPath(_options.Directory, environment.ContentRootPath);

        var shadowRoot = string.IsNullOrWhiteSpace(_options.ShadowDirectory)
            ? Path.Combine(Path.GetTempPath(), "mqtt-bridger", "shadow")
            : Path.GetFullPath(_options.ShadowDirectory, environment.ContentRootPath);

        _loader = new PluginLoader(shadowRoot, loggerFactory.CreateLogger<PluginLoader>());
    }

    public string PluginsDirectory { get; }

    public IReadOnlyCollection<PluginHost> Plugins => _plugins.Values.OrderBy(p => p.Id).ToArray();

    /// <summary>Raised when a plugin is added, removed or changes status.</summary>
    public event Action? PluginsChanged;

    public PluginHost? Find(string id) => _plugins.GetValueOrDefault(id);

    public async Task<bool> LoadAsync(string id)
    {
        if (Find(id) is not { } plugin)
        {
            return false;
        }

        await plugin.StartAsync();
        return true;
    }

    public async Task<bool> UnloadAsync(string id)
    {
        if (Find(id) is not { } plugin)
        {
            return false;
        }

        await plugin.StopAsync(removeDevices: true, byUser: true);
        return true;
    }

    public async Task<bool> ReloadAsync(string id)
    {
        if (Find(id) is not { } plugin)
        {
            return false;
        }

        await plugin.ReloadAsync();
        return true;
    }

    /// <summary>Re-reads the plugins folder: loads new plugins, unloads deleted ones.</summary>
    public async Task RescanAsync()
    {
        var folders = Directory.Exists(PluginsDirectory)
            ? Directory.EnumerateDirectories(PluginsDirectory).Select(Path.GetFileName).OfType<string>()
            : [];

        var known = _plugins.Values.Select(p => Path.GetFileName(p.SourceDirectory));

        foreach (var folder in folders.Union(known, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            await ReconcileAsync(folder, fileChanged: false);
        }
    }

    public string ConfigPath(PluginHost plugin) => Path.Combine(plugin.SourceDirectory, PluginLoader.ConfigFileName);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(PluginsDirectory);
        _loader.CleanShadowRoot();

        _logger.LogInformation("Watching plugins in {Directory}", PluginsDirectory);
        await RescanAsync();

        _watcher = new FileSystemWatcher(PluginsDirectory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };

        _watcher.Created += OnFileSystemEvent;
        _watcher.Changed += OnFileSystemEvent;
        _watcher.Deleted += OnFileSystemEvent;
        _watcher.Renamed += (_, e) =>
        {
            OnFileSystemEvent(null, new FileSystemEventArgs(WatcherChangeTypes.Deleted, PluginsDirectory, e.OldName));
            OnFileSystemEvent(null, e);
        };
        _watcher.Error += (_, e) =>
        {
            _logger.LogWarning(e.GetException(), "File watcher error; rescanning");
            _ = RescanAsync();
        };
        _watcher.EnableRaisingEvents = true;

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _watcher?.Dispose();
        await base.StopAsync(cancellationToken);

        // Keep devices registered (detached) so the shutdown can mark them 'disconnected'.
        await Task.WhenAll(_plugins.Values.Select(p => p.StopAsync(removeDevices: false)));
    }

    private void OnFileSystemEvent(object? sender, FileSystemEventArgs e)
    {
        var relative = Path.GetRelativePath(PluginsDirectory, e.FullPath);
        var folder = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];

        if (string.IsNullOrEmpty(folder) || folder == "..")
        {
            return;
        }

        // Build output and editors produce bursts of events; act once things settle.
        var debounce = new CancellationTokenSource();
        _pendingChanges.AddOrUpdate(folder, debounce, (_, old) =>
        {
            old.Cancel();
            return debounce;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_options.ReloadDebounceMilliseconds, debounce.Token);
                _pendingChanges.TryRemove(new KeyValuePair<string, CancellationTokenSource>(folder, debounce));
                await ReconcileAsync(folder, fileChanged: true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handling change in plugin folder {Folder} failed", folder);
            }
            finally
            {
                debounce.Dispose();
            }
        });
    }

    private async Task ReconcileAsync(string folder, bool fileChanged)
    {
        if (folder.StartsWith('_') || folder.StartsWith('.'))
        {
            return;
        }

        var directory = Path.Combine(PluginsDirectory, folder);
        var id = HomieId.Normalize(folder);

        await _reconcileLock.WaitAsync();
        try
        {
            var existing = Find(id);
            var present = PluginLoader.LooksLikePlugin(directory);

            if (!present && existing is not null)
            {
                _logger.LogInformation("Plugin folder {Folder} removed; unloading", folder);
                await existing.StopAsync(removeDevices: true);
                existing.StatusChanged -= OnPluginStatusChanged;
                _plugins.TryRemove(id, out _);
                PluginsChanged?.Invoke();
            }
            else if (present && existing is null)
            {
                _logger.LogInformation("Found plugin {PluginId} in {Folder}", id, folder);
                var plugin = new PluginHost(id, directory, _options, _loader, _registry, _loggerFactory);
                plugin.StatusChanged += OnPluginStatusChanged;
                _plugins[id] = plugin;
                PluginsChanged?.Invoke();
                await plugin.StartAsync();
            }
            else if (present && existing is not null && fileChanged && !existing.StoppedByUser)
            {
                await existing.ReloadAsync();
            }
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    private void OnPluginStatusChanged(PluginHost plugin) => PluginsChanged?.Invoke();
}
