using Microsoft.AspNetCore.Components;
using MqttBridger.Ui.Services;

namespace MqttBridger.Ui.Components.Shared;

/// <summary>
/// Base for interactive pages that show live host state: loads on start, then refreshes every few seconds.
/// </summary>
public abstract class PollingComponentBase : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource _disposed = new();

    [Inject]
    protected BridgerApiClient Api { get; set; } = default!;

    protected string? Error { get; set; }

    protected bool Loaded { get; private set; }

    protected virtual TimeSpan RefreshInterval => TimeSpan.FromSeconds(3);

    protected abstract Task LoadAsync(CancellationToken cancellationToken);

    protected override async Task OnInitializedAsync()
    {
        await RefreshAsync();
        _ = PollAsync();
    }

    protected async Task RefreshAsync()
    {
        try
        {
            await LoadAsync(_disposed.Token);
            Loaded = true;
        }
        catch (HttpRequestException ex)
        {
            Error = $"Can't reach the Bridger host: {ex.Message}";
        }
        catch (BridgerApiException ex)
        {
            Error = ex.Message;
        }
    }

    /// <summary>Runs a user action, shows its error if any, then refreshes.</summary>
    protected async Task RunAsync(Func<Task> action)
    {
        try
        {
            Error = null;
            await action();
        }
        catch (Exception ex) when (ex is HttpRequestException or BridgerApiException)
        {
            Error = ex.Message;
        }

        await RefreshAsync();
    }

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(RefreshInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(_disposed.Token))
            {
                await RefreshAsync();
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _disposed.Cancel();
        _disposed.Dispose();
        GC.SuppressFinalize(this);
    }
}
