using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MqttBridger.Devices;
using MqttBridger.Host.Configuration;
using MqttBridger.Host.Homie;

namespace MqttBridger.Host.HomeAssistant;

/// <summary>
/// Derives Home Assistant MQTT discovery configs from Homie device definitions.
/// Plugins can refine the result with <see cref="HomeAssistantHints"/>.
/// </summary>
public sealed class HomeAssistantDiscovery(IOptions<BridgerOptions> options, HomieTopics topics)
{
    private readonly HomeAssistantOptions _options = options.Value.HomeAssistant;

    public bool Enabled => _options.Enabled;

    public IReadOnlyList<(string Topic, string Payload)> BuildConfigs(DeviceDefinition device)
    {
        if (!_options.Enabled)
        {
            return [];
        }

        var configs = new List<(string, string)>();
        var deviceInfo = BuildDeviceInfo(device);

        foreach (var node in device.Nodes)
        {
            foreach (var property in node.Properties)
            {
                var hints = property.HomeAssistant ?? new HomeAssistantHints();
                if (!hints.Enabled)
                {
                    continue;
                }

                if (!property.Retained)
                {
                    // Events: a settable enum becomes one button per value (commands such as reload/rescan).
                    if (property.Settable && property.Datatype == HomieDatatype.Enum)
                    {
                        foreach (var value in (property.Format ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            configs.Add(BuildButton(device, node, property, value, deviceInfo));
                        }
                    }

                    continue;
                }

                configs.Add(BuildEntity(device, node, property, hints, deviceInfo));
            }
        }

        return configs;
    }

    private (string, string) BuildEntity(
        DeviceDefinition device,
        NodeDefinition node,
        PropertyDefinition property,
        HomeAssistantHints hints,
        JsonObject deviceInfo)
    {
        var component = hints.Component ?? DeriveComponent(property);
        var objectId = $"{node.Id}_{property.Id}";

        var json = CommonPayload(device, objectId, property.Name, deviceInfo);
        json["state_topic"] = topics.Property(device.Id, node.Id, property.Id);

        if (property.Settable)
        {
            json["command_topic"] = topics.Set(device.Id, node.Id, property.Id);
        }

        Set(json, "unit_of_measurement", property.Unit);
        Set(json, "device_class", hints.DeviceClass ?? (property.Datatype == HomieDatatype.Datetime ? "timestamp" : null));
        Set(json, "state_class", hints.StateClass);
        Set(json, "icon", hints.Icon);
        Set(json, "entity_category", hints.EntityCategory);

        switch (component)
        {
            case "switch":
                json["payload_on"] = "true";
                json["payload_off"] = "false";
                json["state_on"] = "true";
                json["state_off"] = "false";
                break;

            case "binary_sensor":
                json["payload_on"] = "true";
                json["payload_off"] = "false";
                break;

            case "number":
                ApplyRange(json, property.Format);
                break;

            case "select":
                json["options"] = new JsonArray((property.Format ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(v => (JsonNode)v!)
                    .ToArray());
                break;
        }

        return (ConfigTopic(component, device.Id, objectId), json.ToJsonString(HomieTopics.WireJson));
    }

    private (string, string) BuildButton(DeviceDefinition device, NodeDefinition node, PropertyDefinition property, string value, JsonObject deviceInfo)
    {
        var objectId = $"{node.Id}_{property.Id}_{value}";
        var json = CommonPayload(device, objectId, $"{node.Name} {value}", deviceInfo);
        json["command_topic"] = topics.Set(device.Id, node.Id, property.Id);
        json["payload_press"] = value;

        return (ConfigTopic("button", device.Id, objectId), json.ToJsonString(HomieTopics.WireJson));
    }

    private JsonObject CommonPayload(DeviceDefinition device, string objectId, string name, JsonObject deviceInfo)
    {
        var availability = new JsonArray
        {
            new JsonObject
            {
                ["topic"] = topics.State(device.Id),
                ["payload_available"] = "ready",
                ["payload_not_available"] = "lost",
            },
        };

        if (device.Id != topics.RootDeviceId)
        {
            // A child is only available while the bridge itself is up.
            availability.Add(new JsonObject
            {
                ["topic"] = topics.State(topics.RootDeviceId),
                ["payload_available"] = "ready",
                ["payload_not_available"] = "lost",
            });
        }

        return new JsonObject
        {
            ["name"] = name,
            ["unique_id"] = $"{device.Id}_{objectId}",
            ["availability"] = availability,
            ["availability_mode"] = "all",
            ["device"] = deviceInfo.DeepClone(),
            ["origin"] = new JsonObject { ["name"] = "MQTT Bridger" },
        };
    }

    private JsonObject BuildDeviceInfo(DeviceDefinition device)
    {
        var json = new JsonObject
        {
            ["identifiers"] = new JsonArray($"mqtt-bridger_{device.Id}"),
            ["name"] = device.Name,
        };

        Set(json, "manufacturer", device.Manufacturer);
        Set(json, "model", device.Model);

        if (device.Id != topics.RootDeviceId)
        {
            json["via_device"] = $"mqtt-bridger_{topics.RootDeviceId}";
        }

        return json;
    }

    private string ConfigTopic(string component, string deviceId, string objectId) =>
        $"{_options.DiscoveryPrefix}/{component}/{deviceId}/{objectId}/config";

    private static string DeriveComponent(PropertyDefinition property) => property.Datatype switch
    {
        HomieDatatype.Boolean => property.Settable ? "switch" : "binary_sensor",
        HomieDatatype.Integer or HomieDatatype.Float => property.Settable ? "number" : "sensor",
        HomieDatatype.Enum => property.Settable ? "select" : "sensor",
        HomieDatatype.String => property.Settable ? "text" : "sensor",
        _ => "sensor",
    };

    private static void ApplyRange(JsonObject json, string? format)
    {
        if (string.IsNullOrEmpty(format))
        {
            return;
        }

        var parts = format.Split(':');
        string[] keys = ["min", "max", "step"];

        for (var i = 0; i < parts.Length && i < keys.Length; i++)
        {
            if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                json[keys[i]] = value;
            }
        }
    }

    private static void Set(JsonObject json, string key, string? value)
    {
        if (value is not null)
        {
            json[key] = value;
        }
    }
}
