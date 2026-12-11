using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using MqttBridger.Plugins;

namespace MqttBridger.Host.Plugins;

/// <summary>A plugin problem that a restart won't fix (bad config, no plugin type). The host waits for a change instead.</summary>
public sealed class PluginConfigurationException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A loaded plugin: its load context, instance and the shadow folder it was loaded from.</summary>
internal sealed class LoadedPlugin(PluginLoadContext context, IBridgePlugin instance, string shadowDirectory)
{
    public PluginLoadContext? Context { get; private set; } = context;

    public IBridgePlugin? Instance { get; private set; } = instance;

    public string ShadowDirectory { get; } = shadowDirectory;

    /// <summary>Releases the instance and starts unloading. Returns a weak reference to watch the unload.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public WeakReference Release()
    {
        var weak = new WeakReference(Context);
        Instance = null;
        ClearSerializerCaches();
        Context?.Unload();
        Context = null;
        return weak;
    }

    /// <summary>
    /// System.Text.Json keeps the metadata of the last types it (de)serialized in process-wide caches,
    /// which would hold the plugin's options type and with it the whole load context.
    /// The runtime clears those caches for hot reload; we use the same hook before unloading.
    /// </summary>
    private static void ClearSerializerCaches() =>
        typeof(JsonSerializer).Assembly
            .GetType("System.Text.Json.JsonSerializerOptionsUpdateHandler")?
            .GetMethod("ClearCache", BindingFlags.Public | BindingFlags.Static)?
            .Invoke(null, [null]);
}

/// <summary>
/// Copies a plugin folder to a shadow location (so Windows doesn't lock the originals),
/// loads it in its own collectible context, and binds its options from <c>config.json</c>.
/// </summary>
internal sealed class PluginLoader(string shadowRoot, ILogger logger)
{
    public const string ConfigFileName = "config.json";

    public static bool LooksLikePlugin(string directory) =>
        Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.deps.json").Any();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public LoadedPlugin Load(string pluginId, string sourceDirectory)
    {
        var mainAssemblyName = FindMainAssembly(sourceDirectory);
        var shadowDirectory = Path.Combine(shadowRoot, pluginId, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        CopyDirectory(sourceDirectory, shadowDirectory);

        var mainAssemblyPath = Path.Combine(shadowDirectory, mainAssemblyName + ".dll");
        var context = new PluginLoadContext(pluginId, mainAssemblyPath);

        try
        {
            var assembly = context.LoadFromAssemblyPath(mainAssemblyPath);
            var pluginTypes = assembly.GetExportedTypes()
                .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IBridgePlugin).IsAssignableFrom(t))
                .ToArray();

            if (pluginTypes.Length != 1)
            {
                throw new PluginConfigurationException(
                    $"{mainAssemblyName}.dll must contain exactly one public IBridgePlugin class; found {pluginTypes.Length}. " +
                    "If it is 0, check that MqttBridger.Abstractions.dll was not copied into the plugin folder.");
            }

            var instance = (IBridgePlugin)Activator.CreateInstance(pluginTypes[0])!;
            logger.LogDebug("Loaded {Type} from {Path}", pluginTypes[0].FullName, mainAssemblyPath);
            return new LoadedPlugin(context, instance, shadowDirectory);
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    /// <summary>
    /// Reads <c>config.json</c> from the source folder into the plugin's options type and validates it.
    /// A fresh <see cref="JsonSerializerOptions"/> per call keeps no metadata cache alive after unload.
    /// </summary>
    public static object? BindOptions(IBridgePlugin plugin, string sourceDirectory)
    {
        var optionsType = plugin.OptionsType;
        if (optionsType is null)
        {
            return null;
        }

        var path = Path.Combine(sourceDirectory, ConfigFileName);
        var json = File.Exists(path) ? File.ReadAllText(path) : "{}";

        var serializerOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        serializerOptions.Converters.Add(new JsonStringEnumConverter());

        object options;
        try
        {
            options = JsonSerializer.Deserialize(json, optionsType, serializerOptions) ?? Activator.CreateInstance(optionsType)!;
        }
        catch (JsonException ex)
        {
            throw new PluginConfigurationException($"{ConfigFileName}: {ex.Message}", ex);
        }

        var errors = OptionsValidator.Validate(options);
        if (errors.Count > 0)
        {
            throw new PluginConfigurationException($"{ConfigFileName} is invalid: {string.Join("; ", errors)}");
        }

        return options;
    }

    /// <summary>Waits for the context to be collected, then deletes its shadow folder.</summary>
    public async Task VerifyUnloadAsync(string pluginId, WeakReference context, string shadowDirectory)
    {
        // Unloading finishes only after in-flight work (pending timers, log queues, thread-pool items) lets go.
        for (var attempt = 0; attempt < 30 && context.IsAlive; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200 * Math.Min(attempt + 1, 10)));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        var instance = Path.GetFileName(shadowDirectory);
        if (context.IsAlive)
        {
            logger.LogWarning(
                "Plugin {PluginId} ({Instance}) did not unload; something still references its types " +
                "(static event, timer, cached delegate). Its memory stays in use until the host restarts.", pluginId, instance);
            return;
        }

        logger.LogDebug("Plugin {PluginId} ({Instance}) unloaded", pluginId, instance);
        TryDeleteDirectory(shadowDirectory);
    }

    public void CleanShadowRoot()
    {
        if (!Directory.Exists(shadowRoot))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(shadowRoot))
        {
            TryDeleteDirectory(directory);
        }
    }

    private static string FindMainAssembly(string directory)
    {
        // Every SDK-built project emits exactly one <AssemblyName>.deps.json next to its main assembly.
        var depsFiles = Directory.GetFiles(directory, "*.deps.json");
        if (depsFiles.Length != 1)
        {
            throw new PluginConfigurationException(
                $"Expected exactly one *.deps.json in '{directory}', found {depsFiles.Length}.");
        }

        var name = Path.GetFileName(depsFiles[0])[..^".deps.json".Length];
        if (!File.Exists(Path.Combine(directory, name + ".dll")))
        {
            throw new PluginConfigurationException($"'{name}.dll' not found in '{directory}'.");
        }

        return name;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private void TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Could not delete shadow folder {Directory}: {Message}", directory, ex.Message);
        }
    }
}
