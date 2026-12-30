using Microsoft.AspNetCore.Components;

namespace WebfrontCore.Components.UI.Controls;

/// <summary>
/// Runs a refresh of the page it is on every few seconds, for as long as the page is open. Shows nothing, and leaves
/// it to the page to render when something has changed.
/// </summary>
public class RefreshTimer : ComponentBase, IDisposable
{
    [Parameter, EditorRequired] public Func<Task> OnTick { get; set; } = default!;
    [Parameter] public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender)
        {
            _ = RunAsync(_cts.Token);
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(Interval);

        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    await InvokeAsync(OnTick);
                }
                catch
                {
                    // Ignore refresh errors
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when component is disposed
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
