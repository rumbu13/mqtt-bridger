using System.Reflection;
using System.Runtime.Loader;

namespace MqttBridger.Host.Plugins;

/// <summary>
/// A collectible load context per plugin. Contract assemblies always come from the host
/// so that <c>IBridgePlugin</c> and friends have one identity; everything else resolves
/// from the plugin's own folder via its <c>.deps.json</c>.
/// </summary>
internal sealed class PluginLoadContext(string pluginId, string mainAssemblyPath)
    : AssemblyLoadContext($"plugin:{pluginId}", isCollectible: true)
{
    private static readonly HashSet<string> SharedAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "MqttBridger.Abstractions",
        "Microsoft.Extensions.Logging.Abstractions",
        "Microsoft.Extensions.DependencyInjection.Abstractions",
        "Microsoft.Extensions.Primitives",
    };

    private readonly AssemblyDependencyResolver _resolver = new(mainAssemblyPath);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not null && SharedAssemblies.Contains(assemblyName.Name))
        {
            return null; // fall back to the default context (the host's copy)
        }

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}
