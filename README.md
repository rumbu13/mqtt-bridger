# MQTT Bridger

A .NET 11 host that bridges devices and services to MQTT through plugins.
Every plugin publishes its devices using the [Homie 5](https://homieiot.github.io/) convention,
with optional Home Assistant MQTT discovery derived automatically.

- **Plugins** are folders the host watches. Drop one in to load it, change any file (including `config.json`) to reload it, delete it to unload it.
- Each plugin runs in its own **collectible AssemblyLoadContext**, so it really unloads.
- **Faults** restart the plugin with exponential backoff.
- The Bridger is itself a **Homie device** (`mqtt-bridger`), the parent of every plugin device, with commands to load, unload and reload plugins.
- A **REST API** in the host, and a **separate Blazor UI** that uses it.

See [docs/architecture.md](docs/architecture.md) for the design.

## Solution layout

| Project | What it is |
|---|---|
| `src/MqttBridger.Abstractions` | Contracts for plugins: `BridgePlugin<TOptions>`, device builder, attributes, Homie value conversion |
| `src/MqttBridger.Host` | The service: MQTT, Homie 5 publishing, HA discovery, plugin loading, control device, REST API |
| `src/MqttBridger.Ui` | Blazor Server admin UI (separate app, talks to the host REST API) |
| `plugins/MqttBridger.Plugins.Demo` | Simulated thermostat, light and motion sensor that exercise the whole API |

## Running it in Visual Studio (Windows)

1. Run an MQTT broker, e.g. `docker run -p 1883:1883 eclipse-mosquitto:2 mosquitto -c /mosquitto-no-auth.conf`.
2. Open `MqttBridger.slnx` (Visual Studio 2026 or later, .NET 11 SDK).
3. Set the broker in `src/MqttBridger.Host/appsettings.json` (`Bridger:Mqtt`). Put the password in user secrets.
4. Pick the **Host + UI** launch profile (from `MqttBridger.slnLaunch`) and press F5.
   - Building the host also builds the demo plugin, which deploys itself to `artifacts/plugins/demo/`.
   - In Development the host watches `artifacts/plugins/`.
   - The UI opens on http://localhost:5090 (user `admin`, password `admin` in Development).
5. Change `artifacts/plugins/demo/config.json`, or rebuild the demo plugin while the host runs: it reloads.

Breakpoints in plugins work as usual; the host loads a shadow copy with its `.pdb`.

## MQTT topics

```
homie/5/mqtt-bridger/$state                        ready | disconnected | lost (last will)
homie/5/mqtt-bridger/$description                  lists every plugin device as a child
homie/5/mqtt-bridger/plugin-demo/status            stopped | starting | running | restarting | failed
homie/5/mqtt-bridger/plugin-demo/command/set       load | unload | reload
homie/5/mqtt-bridger/bridger/command/set           rescan

homie/5/demo-thermostat/$description
homie/5/demo-thermostat/climate/setpoint           21
homie/5/demo-thermostat/climate/setpoint/set       ← commands
homie/5/demo-thermostat/climate/setpoint/$target
homie/5/demo-thermostat/$log/warn                  e.g. rejected commands

homeassistant/<component>/<device>/<node>_<property>/config
```

## Writing a plugin

Create a class library under `plugins/`, copying the demo's `.csproj`
(`EnableDynamicLoading`, and the Abstractions reference with `Private=false` / `ExcludeAssets=runtime`).

```csharp
public sealed class MyOptions
{
    [Required] public string Address { get; set; } = "";
    [Range(1, 3600)] public int PollSeconds { get; set; } = 10;
}

public sealed class MyPlugin : BridgePlugin<MyOptions>
{
    protected override async Task OnStartAsync(CancellationToken cancellationToken)
    {
        var device = await Devices.AddAsync(
            DeviceBuilder.Create("boiler", "Boiler")
                .Node("water", "Water", node => node
                    .Property<double>("temperature", p => p.Unit("°C"))
                    .Property<double>("setpoint", p => p.Unit("°C").Range(30, 80, 1).OnSet(SetSetpointAsync)))
                .Build(),
            cancellationToken);

        await device.SetStateAsync(DeviceState.Ready, cancellationToken);

        RunInBackground(async stopping =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Options.PollSeconds));
            while (await timer.WaitForNextTickAsync(stopping))
            {
                await device.Property<double>("water", "temperature").PublishAsync(await ReadTemperatureAsync(), stopping);
            }
        });
    }

    private async Task SetSetpointAsync(SetRequest<double> request, CancellationToken cancellationToken)
    {
        await WriteSetpointAsync(request.Value);                // talk to the real device
        await request.Property.PublishAsync(request.Value, cancellationToken); // then confirm the actual value
    }
}
```

Or describe the device with attributes and let the host map it (see `DemoLight.cs`):

```csharp
[HomieDevice("demo-light", Name = "Demo light")]
public sealed class DemoLight
{
    [HomieNode("light")] public LightNode Light { get; } = new();
}

public sealed class LightNode
{
    [HomieProperty("on", Settable = true)] public bool On { get; set; }
    [HomieProperty("brightness", Unit = "%", Format = "0:100", Settable = true)] public int Brightness { get; set; }
}

var light = await Devices.AddModelAsync(new DemoLight(), cancellationToken);
light.Model.Light.Brightness = 50;
await light.PublishChangesAsync();
```

Rules for plugins that unload cleanly: don't subscribe to static events, stop timers and loops when
`Context.Stopping` is cancelled (`RunInBackground` does that for you), and dispose what you create in `OnStopAsync`/`DisposeAsync`.
The host logs a warning if a plugin's load context stays alive after unloading.

## REST API

All endpoints need `X-Api-Key` when `Bridger:Api:ApiKey` is set.

| Method | Path | |
|---|---|---|
| GET | `/api/status` | version, MQTT connection, counts |
| GET | `/api/plugins`, `/api/plugins/{id}` | plugin status |
| POST | `/api/plugins/{id}/load` · `/unload` · `/reload`, `/api/plugins/rescan` | control |
| GET/PUT | `/api/plugins/{id}/config` | read / write `config.json` (writing reloads the plugin) |
| GET | `/api/devices?plugin={id}`, `/api/devices/{id}` | devices with current values |
| POST | `/api/devices/{id}/{node}/{property}` `{ "value": "21.5" }` | same as an MQTT `/set` |

## Running on Linux with systemd

```bash
dotnet publish src/MqttBridger.Host -c Release -r linux-x64 --self-contained false -o /opt/mqtt-bridger
mkdir -p /opt/mqtt-bridger/plugins/demo
dotnet publish plugins/MqttBridger.Plugins.Demo -c Release -o /opt/mqtt-bridger/plugins/demo
sudo useradd --system --home /opt/mqtt-bridger mqtt-bridger && sudo chown -R mqtt-bridger /opt/mqtt-bridger
sudo cp /opt/mqtt-bridger/mqtt-bridger.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now mqtt-bridger
```

`UseSystemd()` only activates under systemd, so the same build runs as a console app anywhere else.
Settings can be overridden with environment variables, e.g. `Bridger__Mqtt__Password=...` in the unit file.

## License

MIT
