using System.Text.Json.Serialization;
using MqttBridger.Host.Api;
using MqttBridger.Host.Configuration;
using MqttBridger.Host.Control;
using MqttBridger.Host.HomeAssistant;
using MqttBridger.Host.Homie;
using MqttBridger.Host.Mqtt;
using MqttBridger.Host.Plugins;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// No-op unless started by systemd (Type=notify); on Windows/Visual Studio it runs as a console app.
builder.Host.UseSystemd();

builder.Host.UseSerilog((context, services, logger) => logger
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services));

builder.Services.AddOptions<BridgerOptions>()
    .Bind(builder.Configuration.GetSection(BridgerOptions.Section))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Hosted services start in registration order and stop in reverse:
// MQTT connects first, the control device registers the root, then plugins load.
builder.Services.AddSingleton<MqttNetTransport>();
builder.Services.AddSingleton<IMqttTransport>(sp => sp.GetRequiredService<MqttNetTransport>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttNetTransport>());

builder.Services.AddSingleton<HomieTopics>();
builder.Services.AddSingleton<HomeAssistantDiscovery>();
builder.Services.AddSingleton<HomieDeviceRegistry>();

builder.Services.AddSingleton<PluginManager>();
builder.Services.AddSingleton<ControlDevice>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ControlDevice>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<PluginManager>());

var app = builder.Build();

app.UseSerilogRequestLogging();
app.MapBridgerApi();

app.Run();
