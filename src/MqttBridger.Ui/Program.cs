using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using MqttBridger.Ui;
using MqttBridger.Ui.Components;
using MqttBridger.Ui.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<UiOptions>()
    .Bind(builder.Configuration.GetSection(UiOptions.Section))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.Cookie.Name = "mqtt-bridger-ui";
    });
builder.Services.AddAuthorization();

builder.Services.AddHttpClient<BridgerApiClient>((services, http) =>
{
    var options = services.GetRequiredService<IOptions<UiOptions>>().Value;
    http.BaseAddress = new Uri(options.HostUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(40);

    if (!string.IsNullOrEmpty(options.ApiKey))
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", options.ApiKey);
    }
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
}

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();

app.MapPost("/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("/login");
});

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
