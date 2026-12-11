using Microsoft.Extensions.Logging;
using MqttBridger.Devices;

namespace MqttBridger.Plugins.Demo;

/// <summary>
/// A device defined with attributes. Sets are assigned to the model and published automatically;
/// <see cref="OnSetAsync"/> runs first and can veto them.
/// </summary>
[HomieDevice("demo-light", Name = "Demo light", Type = "light", Manufacturer = "MQTT Bridger", Model = "Simulated light")]
public sealed class DemoLight(ILogger logger) : IModelSetHandler
{
    [HomieNode("light", Name = "Light")]
    public LightNode Light { get; } = new();

    public ValueTask<bool> OnSetAsync(string nodeId, string propertyId, object? value, CancellationToken cancellationToken)
    {
        logger.LogInformation("Light {Property} set to {Value}", propertyId, value);
        return ValueTask.FromResult(true);
    }
}

public sealed class LightNode
{
    [HomieProperty("on", Name = "Power", Settable = true)]
    public bool On { get; set; }

    [HomieProperty("brightness", Name = "Brightness", Unit = "%", Format = "0:100", Settable = true)]
    public int Brightness { get; set; } = 80;

    [HomieProperty("power", Name = "Power draw", Unit = "W", HaDeviceClass = "power", HaStateClass = "measurement")]
    public double PowerDraw { get; set; }
}
