using System.ComponentModel.DataAnnotations;

namespace MqttBridger.Plugins.Demo;

public sealed class DemoOptions
{
    [Range(1, 3600)]
    public int UpdateIntervalSeconds { get; set; } = 5;

    [Range(5.0, 30.0)]
    public double InitialSetpoint { get; set; } = 21.0;

    public bool SimulateDiscovery { get; set; } = true;

    [Range(0, 100)]
    public int FailureChancePercent { get; set; }
}
