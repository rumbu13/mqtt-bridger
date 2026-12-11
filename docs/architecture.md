# Architecture

## Overview

```
                 ┌──────────────────────────── MqttBridger.Host ─────────────────────────────┐
 plugins/        │                                                                           │
  demo/ ───watch─┤  PluginManager ──► PluginHost (one per folder, supervises restarts)        │
  boiler/        │                        │  load (shadow copy + collectible ALC)            │
                 │                        ▼                                                  │
                 │                   IBridgePlugin ──► IDeviceRegistry (scoped to plugin)    │
                 │                                          │                                │
                 │  ControlDevice ─────────────────────────►│                                │
                 │  (root Homie device)                     ▼                                │
                 │                               HomieDeviceRegistry ──► HomeAssistantDiscovery
                 │                                          │                                │
                 │  REST API (/api/...) ◄───────────────────┤                                │
                 │                                          ▼                                │
                 │                                  IMqttTransport (MQTTnet 5, 1 connection) │
                 └──────────────────────────────────────────┼────────────────────────────────┘
                                                            ▼
 MqttBridger.Ui (Blazor Server) ──HTTP + X-Api-Key──►   MQTT broker
```

## Decisions

| Area | Decision |
|---|---|
| Runtime | .NET 11, ASP.NET Core minimal host. `UseSystemd()` for Linux, plain console on Windows/Visual Studio |
| Logging | Serilog, console + rolling file, configured in appsettings |
| MQTT | MQTTnet 5, one connection owned by the host; plugins never see MQTT. Username/password auth |
| Device model | Homie 5 (`$description` JSON, `$state`, `$log`, `$target`, root/children) |
| Home Assistant | Optional; discovery derived from Homie datatypes, refined with per-property hints |
| Plugin isolation | One collectible `AssemblyLoadContext` per plugin; contracts shared from the host |
| Plugin packaging | One folder per plugin with its build output and `config.json` |
| Instances | One instance per plugin; the plugin manages many devices |
| Configuration | `config.json` bound to the plugin's options class, validated with DataAnnotations |
| Config change | Full restart of the plugin (stop, dispose, unload, load) |
| Faults | Restart with exponential backoff; after `MaxRestartAttempts` the plugin is `failed` and its devices `lost` |
| Persistence | None; retained MQTT messages are the state |
| Control | File system, MQTT (root Homie device), REST API, separate Blazor UI with one admin login |

## Plugin lifecycle

`PluginHost` runs a supervisor loop per plugin:

1. **Load** — copy the folder to a shadow location (`%TEMP%/mqtt-bridger/shadow/<id>/<timestamp>`), so Windows doesn't lock the originals and you can rebuild while the host runs. Find the main assembly from the single `*.deps.json`, load it in a new `PluginLoadContext`, create the one public `IBridgePlugin` class.
2. **Bind options** — read `config.json` from the *source* folder (comments and trailing commas allowed), deserialize into `OptionsType`, validate attributes. A config error marks the plugin `failed` without retrying; fixing the file reloads it.
3. **Start** — `StartAsync(context, options)`. The plugin registers devices through `context.Devices`.
4. **Run** until stopped or until the plugin calls `context.ReportFault(exception)` (also done automatically when a `RunInBackground` loop throws).
5. **Stop** — cancel `context.Stopping`, `StopAsync` (with timeout), `DisposeAsync`, *detach* its devices, unload the context, then verify in the background that it was collected and delete the shadow copy.
6. On a fault: back off `InitialBackoffSeconds × 2^(attempt-1)` (capped at `MaxBackoffSeconds`) and go to 1. A run longer than five minutes resets the attempt counter.

### Detached devices

When a plugin stops, its `DeviceRuntime`s drop every reference into the plugin (definition, handlers, handles) and keep only strings: description, retained values, HA configs. They are published as `init` (or `lost` when the plugin has given up). This way:

- a reload doesn't delete and recreate entities in Home Assistant;
- nothing in the host keeps the plugin's load context alive;
- devices the new instance does not register again within `OrphanGraceSeconds` are removed (retained topics cleared).

Unloading a plugin (REST, MQTT command, or deleting its folder) removes its devices immediately.

### Unload pitfalls handled by the host

- DataAnnotations' `Validator` caches metadata per type forever, so the host evaluates validation attributes itself (`OptionsValidator`).
- System.Text.Json caches metadata of recently used types process-wide; the host clears those caches (the same hook hot reload uses) before unloading.
- Contract assemblies (`MqttBridger.Abstractions`, `Microsoft.Extensions.Logging.Abstractions`, …) always resolve to the host's copy, so type identity holds and plugins can't ship conflicting versions.

## Homie 5 mapping

- Root device: `mqtt-bridger` (configurable). Its `$description.children` lists all plugin devices; each plugin device has `root` and `parent` set to it.
- The last will sets the root's `$state` to `lost`; a clean shutdown sets every device to `disconnected`.
- `version` in `$description` is a millisecond timestamp, so it always changes and survives restarts.
- Publish order for a device: `$state` (if not ready) → `$description` → HA configs → retained values → `$state=ready`. Everything is republished after a reconnect.
- Commands arrive on one subscription, `homie/5/+/+/+/set`. The payload is validated against the datatype and format (ranges are enforced and rounded to the step, enum values checked) before the plugin sees it. Invalid commands are reported on the device's `$log/warn`.
- Set handlers run off the MQTT receive loop with a 30 s timeout.
- The plugin confirms a set by publishing the actual value. It may publish `$target` first for slow transitions.

| CLR type | Homie datatype |
|---|---|
| `int`, `long`, … | integer |
| `double`, `float`, `decimal` | float |
| `bool` | boolean |
| `string` | string (or enum with `.Enum(...)`) |
| any `enum` | enum (values are the member names in kebab-case) |
| `DateTime`, `DateTimeOffset` | datetime |
| `TimeSpan` | duration |
| `HomieColor` | color |
| `JsonElement` | json |

## Home Assistant mapping

| Homie | HA component |
|---|---|
| boolean | `switch` if settable, else `binary_sensor` |
| integer / float | `number` (min/max/step from format) if settable, else `sensor` |
| enum | `select` if settable, else `sensor` |
| string | `text` if settable, else `sensor` |
| datetime | `sensor` with `device_class: timestamp` |
| non-retained settable enum | one `button` per value (used for the control commands) |

Availability uses both the device's and the root's `$state` (`availability_mode: all`).
Plugin devices link to the Bridger with `via_device`.
`HomeAssistantHints` can override the component and set `device_class`, `state_class`, `icon`, `entity_category`, or hide a property.

## Development loop

- `plugins/Directory.Build.targets` copies every plugin's build output to `artifacts/plugins/<PluginFolderName>/` after build. `config.json` is copied only the first time, so local edits survive.
- `appsettings.Development.json` points the host at `../../artifacts/plugins`.
- The folder watcher debounces bursts of file events (`ReloadDebounceMilliseconds`) and reloads once.
- Folders starting with `_` or `.` are ignored, which is a quick way to disable a plugin.

## Not done yet

- TLS and client certificates for the broker.
- Homie `$broadcast` handling.
- Plugin SDK as a NuGet package for third-party authors.
- Tests.
