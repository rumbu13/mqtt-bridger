using System.ComponentModel.DataAnnotations;

namespace MqttBridger.Ui;

/// <summary>
/// UI settings, bound from the <c>Ui</c> section. Keep the password and API key in user secrets
/// (Visual Studio: right-click the project, Manage User Secrets) or environment variables.
/// </summary>
public sealed class UiOptions
{
    public const string Section = "Ui";

    /// <summary>Base URL of the MQTT Bridger host REST API.</summary>
    [Required, Url]
    public string HostUrl { get; set; } = "http://localhost:5080";

    /// <summary>Must match <c>Bridger:Api:ApiKey</c> on the host.</summary>
    public string? ApiKey { get; set; }

    [Required]
    public string AdminUsername { get; set; } = "admin";

    [Required]
    public string AdminPassword { get; set; } = string.Empty;
}
