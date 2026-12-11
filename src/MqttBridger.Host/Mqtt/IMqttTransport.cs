namespace MqttBridger.Host.Mqtt;

/// <summary>
/// The single broker connection shared by the whole host. Plugins never see it.
/// </summary>
public interface IMqttTransport
{
    bool IsConnected { get; }

    /// <summary>Raised after every (re)connect, once subscriptions are restored. Retained state should be republished here.</summary>
    event Func<CancellationToken, Task>? Connected;

    event Func<string, string, Task>? MessageReceived;

    /// <summary>Publishes a message. Silently dropped while disconnected; retained state is republished on reconnect.</summary>
    Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancellationToken = default);

    /// <summary>Subscribes now (if connected) and after every reconnect.</summary>
    Task SubscribeAsync(string topicFilter, CancellationToken cancellationToken = default);
}
