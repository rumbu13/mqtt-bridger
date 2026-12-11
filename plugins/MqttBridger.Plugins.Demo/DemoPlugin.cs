using Microsoft.Extensions.Logging;
using MqttBridger.Devices;

namespace MqttBridger.Plugins.Demo;

public enum ThermostatMode
{
    Off,
    Heat,
}

/// <summary>
/// Simulated devices that exercise the whole plugin API:
/// a thermostat built with the fluent builder, a light defined with attributes,
/// and a motion sensor that comes and goes at runtime.
/// </summary>
public sealed class DemoPlugin : BridgePlugin<DemoOptions>
{
    private const string ThermostatId = "demo-thermostat";
    private const string MotionId = "demo-motion";

    private readonly Random _random = new();
    private IDevice? _thermostat;
    private ModelDevice<DemoLight>? _light;
    private IDevice? _motion;

    private double _temperature = 18.0;
    private double _setpoint;
    private ThermostatMode _mode = ThermostatMode.Heat;

    protected override async Task OnStartAsync(CancellationToken cancellationToken)
    {
        _setpoint = Options.InitialSetpoint;

        _thermostat = await Devices.AddAsync(BuildThermostat(), cancellationToken);
        await PublishThermostatAsync(cancellationToken);
        await _thermostat.SetStateAsync(DeviceState.Ready, cancellationToken);

        _light = await Devices.AddModelAsync(new DemoLight(Logger), cancellationToken);

        RunInBackground(SimulateAsync);

        if (Options.SimulateDiscovery)
        {
            RunInBackground(SimulateDiscoveryAsync);
        }

        Logger.LogInformation("Demo plugin started, updating every {Interval}s", Options.UpdateIntervalSeconds);
    }

    protected override Task OnStopAsync(CancellationToken cancellationToken)
    {
        Logger.LogInformation("Demo plugin stopping");
        return Task.CompletedTask;
    }

    private DeviceDefinition BuildThermostat() =>
        DeviceBuilder.Create(ThermostatId, "Demo thermostat")
            .Type("thermostat")
            .Manufacturer("MQTT Bridger")
            .Model("Simulated thermostat")
            .Node("climate", "Climate", node => node
                .Property<double>("temperature", p => p
                    .Name("Temperature")
                    .Unit("°C")
                    .HomeAssistant(new HomeAssistantHints { DeviceClass = "temperature", StateClass = "measurement" }))
                .Property<double>("setpoint", p => p
                    .Name("Setpoint")
                    .Unit("°C")
                    .Range(5, 30, 0.5)
                    .OnSet(SetSetpointAsync))
                .Property<ThermostatMode>("mode", p => p
                    .Name("Mode")
                    .OnSet(SetModeAsync))
                .Property<bool>("heating", p => p
                    .Name("Heating")
                    .HomeAssistant(new HomeAssistantHints { DeviceClass = "heat" })))
            .Build();

    private async Task SetSetpointAsync(SetRequest<double> request, CancellationToken cancellationToken)
    {
        // A real plugin would send the value to the device and publish what the device reports back.
        await request.Property.PublishTargetAsync(request.Value, cancellationToken);
        _setpoint = request.Value;
        await request.Property.PublishAsync(_setpoint, cancellationToken);
        Logger.LogInformation("Setpoint changed to {Setpoint} °C", _setpoint);
    }

    private async Task SetModeAsync(SetRequest<ThermostatMode> request, CancellationToken cancellationToken)
    {
        _mode = request.Value;
        await request.Property.PublishAsync(_mode, cancellationToken);
        await PublishThermostatAsync(cancellationToken);
    }

    private async Task SimulateAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Options.UpdateIntervalSeconds));

        while (await timer.WaitForNextTickAsync(stopping))
        {
            if (_random.Next(100) < Options.FailureChancePercent)
            {
                throw new InvalidOperationException("Simulated failure (FailureChancePercent)");
            }

            // Thermostat: heat towards the setpoint, otherwise cool towards 16 °C.
            var target = IsHeating ? _setpoint + 0.5 : 16.0;
            _temperature += (target - _temperature) * 0.1 + (_random.NextDouble() - 0.5) * 0.1;
            await PublishThermostatAsync(stopping);

            // Light: power draw follows brightness.
            var light = _light!.Model.Light;
            light.PowerDraw = light.On ? Math.Round(light.Brightness * 0.09, 1) : 0;
            await _light.PublishChangesAsync(stopping);

            if (_motion is not null)
            {
                await _motion.Property<bool>("sensor", "motion").PublishAsync(_random.Next(4) == 0, stopping);
            }
        }
    }

    private async Task SimulateDiscoveryAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stopping);

            Logger.LogInformation("Motion sensor 'discovered'");
            _motion = await Devices.AddAsync(
                DeviceBuilder.Create(MotionId, "Demo motion sensor")
                    .Type("sensor")
                    .Node("sensor", "Sensor", node => node
                        .Property<bool>("motion", p => p
                            .Name("Motion")
                            .HomeAssistant(new HomeAssistantHints { DeviceClass = "motion" })))
                    .Build(),
                stopping);

            await _motion.Property<bool>("sensor", "motion").PublishAsync(false, stopping);
            await _motion.SetStateAsync(DeviceState.Ready, stopping);

            await Task.Delay(TimeSpan.FromSeconds(60), stopping);

            Logger.LogInformation("Motion sensor 'went away'");
            _motion = null;
            await Devices.RemoveAsync(MotionId, stopping);
        }
    }

    private bool IsHeating => _mode == ThermostatMode.Heat && _temperature < _setpoint;

    private async Task PublishThermostatAsync(CancellationToken cancellationToken)
    {
        var thermostat = _thermostat!;
        await thermostat.Property<double>("climate", "temperature").PublishAsync(Math.Round(_temperature, 2), cancellationToken);
        await thermostat.Property<double>("climate", "setpoint").PublishAsync(_setpoint, cancellationToken);
        await thermostat.Property<ThermostatMode>("climate", "mode").PublishAsync(_mode, cancellationToken);
        await thermostat.Property<bool>("climate", "heating").PublishAsync(IsHeating, cancellationToken);
    }
}
