using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MqttBridger.Devices;
using MqttBridger.Host.Configuration;

namespace MqttBridger.Host.Homie;

/// <summary>
/// Topic layout and <c>$description</c> documents for Homie 5.
/// </summary>
public sealed class HomieTopics(IOptions<BridgerOptions> options)
{
    /// <summary>JSON for MQTT payloads: keeps units such as °C readable instead of \u00B0C.</summary>
    public static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string BaseTopic { get; } = options.Value.Homie.BaseTopic.TrimEnd('/');

    public string RootDeviceId { get; } = options.Value.Homie.RootDeviceId;

    public string SetFilter => $"{BaseTopic}/+/+/+/set";

    public string State(string deviceId) => $"{BaseTopic}/{deviceId}/$state";

    public string Description(string deviceId) => $"{BaseTopic}/{deviceId}/$description";

    public string Log(string deviceId, HomieLogLevel level) => $"{BaseTopic}/{deviceId}/$log/{level.ToWire()}";

    public string Property(string deviceId, string nodeId, string propertyId) => $"{BaseTopic}/{deviceId}/{nodeId}/{propertyId}";

    public string Set(string deviceId, string nodeId, string propertyId) => $"{Property(deviceId, nodeId, propertyId)}/set";

    public string Target(string deviceId, string nodeId, string propertyId) => $"{Property(deviceId, nodeId, propertyId)}/$target";

    /// <summary>Parses <c>{base}/{device}/{node}/{property}/set</c>.</summary>
    public bool TryParseSet(string topic, out string deviceId, out string nodeId, out string propertyId)
    {
        deviceId = nodeId = propertyId = string.Empty;

        if (!topic.StartsWith(BaseTopic + "/", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = topic[(BaseTopic.Length + 1)..].Split('/');
        if (parts.Length != 4 || parts[3] != "set")
        {
            return false;
        }

        (deviceId, nodeId, propertyId) = (parts[0], parts[1], parts[2]);
        return true;
    }

    public string BuildDescription(DeviceDefinition definition, long version, IEnumerable<string>? children)
    {
        var json = new JsonObject
        {
            ["homie"] = "5.0",
            ["version"] = version,
            ["name"] = definition.Name,
        };

        if (definition.Type is not null)
        {
            json["type"] = definition.Type;
        }

        if (definition.Id == RootDeviceId)
        {
            json["children"] = new JsonArray((children ?? []).Order(StringComparer.Ordinal).Select(c => (JsonNode)c!).ToArray());
        }
        else
        {
            json["root"] = RootDeviceId;
            json["parent"] = RootDeviceId;
        }

        var nodes = new JsonObject();
        foreach (var node in definition.Nodes)
        {
            var properties = new JsonObject();
            foreach (var property in node.Properties)
            {
                properties[property.Id] = BuildProperty(property);
            }

            var nodeJson = new JsonObject { ["name"] = node.Name };
            if (node.Type is not null)
            {
                nodeJson["type"] = node.Type;
            }

            nodeJson["properties"] = properties;
            nodes[node.Id] = nodeJson;
        }

        json["nodes"] = nodes;
        return json.ToJsonString(WireJson);
    }

    private static JsonObject BuildProperty(PropertyDefinition property)
    {
        var json = new JsonObject
        {
            ["name"] = property.Name,
            ["datatype"] = property.Datatype.ToWire(),
        };

        if (property.Format is not null)
        {
            json["format"] = property.Format;
        }

        // Homie 5 defaults: settable=false, retained=true. Only write non-defaults.
        if (property.Settable)
        {
            json["settable"] = true;
        }

        if (!property.Retained)
        {
            json["retained"] = false;
        }

        if (property.Unit is not null)
        {
            json["unit"] = property.Unit;
        }

        return json;
    }
}
