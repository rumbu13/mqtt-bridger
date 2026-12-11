namespace MqttBridger.Devices;

/// <summary>
/// Property datatypes defined by the Homie 5 convention.
/// </summary>
public enum HomieDatatype
{
    Integer,
    Float,
    Boolean,
    String,
    Enum,
    Color,
    Datetime,
    Duration,
    Json,
}

/// <summary>
/// Device states defined by the Homie 5 convention.
/// </summary>
public enum DeviceState
{
    Init,
    Ready,
    Disconnected,
    Sleeping,
    Lost,
}

/// <summary>
/// Log levels for the Homie 5 <c>$log</c> topic.
/// </summary>
public enum HomieLogLevel
{
    Debug,
    Info,
    Warn,
    Error,
    Fatal,
}

public static class HomieNames
{
    public static string ToWire(this HomieDatatype datatype) => datatype.ToString().ToLowerInvariant();

    public static string ToWire(this DeviceState state) => state.ToString().ToLowerInvariant();

    public static string ToWire(this HomieLogLevel level) => level.ToString().ToLowerInvariant();
}
