using System.ComponentModel.DataAnnotations;

namespace MqttBridger.Host.Configuration;

/// <summary>
/// Host settings, bound from the <c>Bridger</c> section of appsettings.
/// </summary>
public sealed class BridgerOptions
{
    public const string Section = "Bridger";

    public MqttOptions Mqtt { get; set; } = new();

    public HomieOptions Homie { get; set; } = new();

    public HomeAssistantOptions HomeAssistant { get; set; } = new();

    public PluginOptions Plugins { get; set; } = new();

    public ApiOptions Api { get; set; } = new();
}

public sealed class MqttOptions
{
    [Required]
    public string Host { get; set; } = "localhost";

    [Range(1, 65535)]
    public int Port { get; set; } = 1883;

    public string? Username { get; set; }

    public string? Password { get; set; }

    [Required]
    public string ClientId { get; set; } = "mqtt-bridger";

    [Range(5, 3600)]
    public int KeepAliveSeconds { get; set; } = 30;

    [Range(1, 300)]
    public int ReconnectDelaySeconds { get; set; } = 5;
}

public sealed class HomieOptions
{
    [Required]
    public string BaseTopic { get; set; } = "homie/5";

    /// <summary>Id of the Bridger's own Homie device; every plugin device is its child.</summary>
    [Required]
    public string RootDeviceId { get; set; } = "mqtt-bridger";

    public string RootDeviceName { get; set; } = "MQTT Bridger";
}

public sealed class HomeAssistantOptions
{
    public bool Enabled { get; set; } = true;

    [Required]
    public string DiscoveryPrefix { get; set; } = "homeassistant";
}

public sealed class PluginOptions
{
    /// <summary>Folder watched for plugins, relative to the content root. One subfolder per plugin.</summary>
    [Required]
    public string Directory { get; set; } = "plugins";

    /// <summary>Where plugins are copied before loading, so the originals stay unlocked. Empty = system temp.</summary>
    public string? ShadowDirectory { get; set; }

    [Range(0, 1000)]
    public int MaxRestartAttempts { get; set; } = 10;

    [Range(1, 3600)]
    public int InitialBackoffSeconds { get; set; } = 2;

    [Range(1, 86400)]
    public int MaxBackoffSeconds { get; set; } = 300;

    [Range(1, 300)]
    public int StopTimeoutSeconds { get; set; } = 15;

    /// <summary>After a reload, devices the new instance hasn't re-registered within this time are removed.</summary>
    [Range(0, 3600)]
    public int OrphanGraceSeconds { get; set; } = 60;

    /// <summary>File changes are collected for this long before a plugin is reloaded.</summary>
    [Range(100, 60000)]
    public int ReloadDebounceMilliseconds { get; set; } = 1500;
}

public sealed class ApiOptions
{
    /// <summary>Required in the <c>X-Api-Key</c> header. Empty disables the check (development only).</summary>
    public string? ApiKey { get; set; }
}
