using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Options;
using MqttBridger.Host.Configuration;
using MQTTnet;
using MQTTnet.Protocol;

namespace MqttBridger.Host.Mqtt;

/// <summary>
/// MQTTnet 5 implementation of <see cref="IMqttTransport"/> with a simple reconnect loop.
/// The last will marks the root Homie device as <c>lost</c>.
/// </summary>
public sealed class MqttNetTransport : BackgroundService, IMqttTransport
{
    private readonly BridgerOptions _options;
    private readonly ILogger<MqttNetTransport> _logger;
    private readonly MqttClientFactory _factory = new();
    private readonly IMqttClient _client;
    private readonly ConcurrentDictionary<string, byte> _subscriptions = new();

    public MqttNetTransport(IOptions<BridgerOptions> options, ILogger<MqttNetTransport> logger)
    {
        _options = options.Value;
        _logger = logger;
        _client = _factory.CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;
        _client.DisconnectedAsync += args =>
        {
            if (args.ClientWasConnected)
            {
                _logger.LogWarning("Disconnected from MQTT broker: {Reason}", args.ReasonString ?? args.Reason.ToString());
            }

            return Task.CompletedTask;
        };
    }

    public bool IsConnected => _client.IsConnected;

    public event Func<CancellationToken, Task>? Connected;

    public event Func<string, string, Task>? MessageReceived;

    public async Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancellationToken = default)
    {
        if (!_client.IsConnected)
        {
            _logger.LogTrace("Not connected, dropping publish to {Topic}", topic);
            return;
        }

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(Encoding.UTF8.GetBytes(payload))
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

        try
        {
            await _client.PublishAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Publish to {Topic} failed", topic);
        }
    }

    public async Task SubscribeAsync(string topicFilter, CancellationToken cancellationToken = default)
    {
        if (_subscriptions.TryAdd(topicFilter, 0) && _client.IsConnected)
        {
            await SubscribeCoreAsync(topicFilter, cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var mqtt = _options.Mqtt;
        var willTopic = $"{_options.Homie.BaseTopic}/{_options.Homie.RootDeviceId}/$state";

        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(mqtt.Host, mqtt.Port)
            .WithClientId(mqtt.ClientId)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(mqtt.KeepAliveSeconds))
            .WithWillTopic(willTopic)
            .WithWillPayload(Encoding.UTF8.GetBytes("lost"))
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        if (!string.IsNullOrEmpty(mqtt.Username))
        {
            builder.WithCredentials(mqtt.Username, mqtt.Password);
        }

        var clientOptions = builder.Build();

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!_client.IsConnected)
            {
                try
                {
                    _logger.LogInformation("Connecting to MQTT broker {Host}:{Port}", mqtt.Host, mqtt.Port);
                    await _client.ConnectAsync(clientOptions, stoppingToken);
                    _logger.LogInformation("Connected to MQTT broker");

                    foreach (var filter in _subscriptions.Keys)
                    {
                        await SubscribeCoreAsync(filter, stoppingToken);
                    }

                    await RaiseConnectedAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("MQTT connect failed: {Message}", ex.Message);
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(mqtt.ReconnectDelaySeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        if (_client.IsConnected)
        {
            // A clean disconnect does not trigger the last will; the registry has already published 'disconnected'.
            await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), cancellationToken);
        }
    }

    public override void Dispose()
    {
        _client.Dispose();
        base.Dispose();
    }

    private Task SubscribeCoreAsync(string topicFilter, CancellationToken cancellationToken)
    {
        var subscribeOptions = _factory.CreateSubscribeOptionsBuilder()
            .WithTopicFilter(filter => filter
                .WithTopic(topicFilter)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .Build();

        return _client.SubscribeAsync(subscribeOptions, cancellationToken);
    }

    private async Task RaiseConnectedAsync(CancellationToken cancellationToken)
    {
        if (Connected is null)
        {
            return;
        }

        foreach (var handler in Connected.GetInvocationList().Cast<Func<CancellationToken, Task>>())
        {
            try
            {
                await handler(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Connected handler failed");
            }
        }
    }

    private async Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        if (MessageReceived is null)
        {
            return;
        }

        var message = args.ApplicationMessage;
        var payload = Encoding.UTF8.GetString(message.Payload);

        try
        {
            await MessageReceived(message.Topic, payload);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Handling message on {Topic} failed", message.Topic);
        }
    }
}
