using Microsoft.AspNetCore.Components;
using SharedLibraryCore.Dtos;
using WebfrontCore.Core.Services;
using WebfrontCore.Components.Features.Servers.Models;

namespace WebfrontCore.Components.Features.Servers.Pages;

public partial class ServerScoreboard
{
    [Inject] public required IWebfrontDataService DataService { get; set; }
    [Inject] public required AppState AppState { get; set; }
    [Inject] public required ILogger<ServerScoreboard> Logger { get; set; }
    [Parameter, EditorRequired] public string Id { get; set; } = default!;
    private ScoreboardInfo? ScoreboardModel { get; set; }
    private SideContextMenuItems? ContextItems { get; set; }
    private PeriodicTimer? _refreshTimer;
    private CancellationTokenSource? _cts;
    private string? _previousId;
    private List<ServerInfo> _servers = [];
    private bool _isServerGone;

    protected override async Task OnParametersSetAsync()
    {
        // If ID changed, reset and reload
        if (_previousId != Id)
        {
            _previousId = Id;
            ScoreboardModel = null; // Reset to show loader on ID change
            ContextItems = null;
            _servers = [];
            _isServerGone = false;

            // Cancel previous timer if running
            await (_cts?.CancelAsync() ?? Task.CompletedTask);
            _cts?.Dispose();
            _refreshTimer?.Dispose();

            await LoadDataAsync();

            // Start refresh timer
            _cts = new CancellationTokenSource();
            _refreshTimer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            _ = RefreshScoreboardAsync();
        }
    }

    private async Task LoadDataAsync()
    {
        try
        {
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading scoreboard data for server {ServerId}", Id);
        }
    }

    private async Task RefreshAsync()
    {
        // Fetch the specific server scoreboard
        ScoreboardModel = await DataService.GetServerScoreboardAsync(Id);
        _isServerGone = ScoreboardModel == null;

        // Only load context menu again when servers were added or removed
        var servers = await _servers.FollowAsync(DataService.GetServerIds(), () => DataService.GetServersAsync());
        if (ContextItems != null && ReferenceEquals(servers, _servers))
        {
            return;
        }

        _servers = servers;
        ContextItems = new SideContextMenuItems
        {
            MenuTitle = AppState.Loc("WEBFRONT_CONTEXT_MENU_GLOBAL_SERVER"),
            Items = servers.Select(server => new SideContextMenuItem
            {
                IsLink = true,
                Reference = $"/scoreboard/{server.Id}",
                Title = server.Name,
                IsActive = server.Id == Id,
                IsCollapse = true,
                Meta = server.Game.ToString()
            }).ToList()
        };
    }

    private async Task RefreshScoreboardAsync()
    {
        try
        {
            while (_refreshTimer != null && _cts != null && await _refreshTimer.WaitForNextTickAsync(_cts.Token))
            {
                try
                {
                    await RefreshAsync();
                    await InvokeAsync(StateHasChanged);
                }
                catch
                {
                    // Ignore refresh errors
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when component is disposed or ID changes
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _refreshTimer?.Dispose();
    }
}
