using IW4MAdmin.Plugins.Stats;
using IW4MAdmin.Plugins.Stats.Web.Dtos;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using SharedLibraryCore;
using SharedLibraryCore.Dtos;
using WebfrontCore.Core.Services;

namespace WebfrontCore.Components.Features.Clients.Statistics;

public partial class StatsOverview
{
    [Inject] public required IWebfrontDataService DataService { get; set; }
    [Inject] public required AppState AppState { get; set; }
    [Inject] public required NavigationManager NavManager { get; set; }
    [Inject] public required ILogger<StatsOverview> Logger { get; set; }
    [Inject] public required IHttpContextAccessor HttpContextAccessor { get; set; }

    [SupplyParameterFromQuery(Name = "serverId")]
    public string? ServerId { get; set; }

    [SupplyParameterFromQuery(Name = "category")]
    public string? PerformanceBucket { get; set; }

    [PersistentState(AllowUpdates = true)] public StatsOverviewState? State { get; set; }

    private bool _hasLoaded;
    private string? _previousServerId;
    private string? _previousBucket;
    private bool _firstLoad = true;
    private bool _isLoadingMore;
    private List<ServerInfo> _menuServers = [];

    private const int InitialBatchSize = 25;
    private const int LoadMoreBatchSize = 25;

    protected override async Task OnParametersSetAsync()
    {
        // Initialize state if not restored
        if (State is null)
        {
            State = new StatsOverviewState();
        }
        // Check if we have restored state that matches the current request
        else if (_firstLoad && State.ServerId == ServerId && State.RequestedBucket == PerformanceBucket && State.TopPlayers.Count > 0)
        {
            _firstLoad = false;
            _previousServerId = ServerId;
            _previousBucket = PerformanceBucket;
            _hasLoaded = true;

            if (State.MenuItems is null)
            {
                await GenerateMenu();
            }

            return;
        }

        // Refresh grid when ServerId or bucket changes
        if (_firstLoad || _previousServerId != ServerId || _previousBucket != PerformanceBucket)
        {
            _firstLoad = false;
            _previousServerId = ServerId;
            _previousBucket = PerformanceBucket;
            _hasLoaded = false;

            // Clear loaded items on filter change.
            State.TopPlayers.Clear();
            State.HasMore = true;
            State.NextOffset = 0;
            State.ServerId = ServerId;
            State.RequestedBucket = PerformanceBucket;
            State.PerformanceBucket = PerformanceBucket;

            var allServers = await DataService.GetServersAsync();
            var buckets = StatsMenu.GetBuckets(allServers);

            // Validate category if provided (case-insensitive)
            if (PerformanceBucket != null)
            {
                var matchedBucket = buckets.FirstOrDefault(bucket =>
                    string.Equals(bucket, PerformanceBucket, StringComparison.OrdinalIgnoreCase));
                if (matchedBucket == null)
                {
                    if (HttpContextAccessor.HttpContext is { } httpContext)
                    {
                        httpContext.Response.StatusCode = 404;
                    }

                    NavManager.NavigateTo("/NotFound", replace: true);
                    return;
                }

                // Normalize to the canonical case
                State.PerformanceBucket = matchedBucket;
            }

            // When no bucket or server is selected, auto-select the first bucket alphabetically
            if (ServerId == null && PerformanceBucket == null)
            {
                if (buckets.Count > 0)
                {
                    // The parameter keeps the address's value, so later renders don't look like a change.
                    State.PerformanceBucket = buckets[0];
                }

                State.SelectedServer = null;
            }
            else if (ServerId != null)
            {
                State.SelectedServer = allServers.FirstOrDefault(s => s.Endpoint == ServerId);
            }
            else
            {
                State.SelectedServer = null;
            }

            await GenerateMenu();
            await LoadBatch(InitialBatchSize);
            _hasLoaded = true;
        }
    }

    private async Task LoadBatch(int count)
    {
        if (State is null) return;

        try
        {
            var response = await DataService.GetTopStatsAsync(new WebfrontCore.Controllers.API.Models.TopStatsRequest
            {
                Count = count,
                // Server-side ranking history may be filtered against the stats join,
                // so a single page can consume more underlying rows than it returns.
                // Advance offset by the rows the server actually consumed (NextOffset),
                // not by accumulated `TopPlayers.Count` — otherwise rejected rows get
                // re-walked on every page and pagination livelocks.
                Offset = State.NextOffset,
                ServerId = ServerId,
                PerformanceBucketCode = State.PerformanceBucket
            });

            State.TotalRankedClients = response.TotalRankedClients;
            State.TopPlayers.AddRange(response.Players);
            State.NextOffset = response.NextOffset;

            // Stop when we've drained the source: either the server reports we've
            // consumed every ranked row, or it returned an empty page (defense
            // against a server-side filter rejecting everything in the next slice).
            State.HasMore = response.Players.Count > 0
                            && State.NextOffset < (int)response.TotalRankedClients;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading stats batch");
            State.HasMore = false;
        }
    }

    private async Task LoadMore()
    {
        if (_isLoadingMore || State is null || !State.HasMore) return;
        _isLoadingMore = true;
        StateHasChanged();
        try
        {
            await LoadBatch(LoadMoreBatchSize);
        }
        finally
        {
            _isLoadingMore = false;
            StateHasChanged();
        }
    }

    private async Task GenerateMenu()
    {
        if (State == null) return;
        var servers = await _menuServers.FollowAsync(DataService.GetServerIds(), () => DataService.GetServersAsync());
        _menuServers = servers;

        State.MenuItems = new SideContextMenuItems
        {
            MenuTitle = AppState.Loc("WEBFRONT_CONTEXT_MENU_GLOBAL_GAME"),
            Items = StatsMenu.BuildItems(NavManager, "/stats/top", servers,
                AppState.Loc("WEBFRONT_STATS_INDEX_CATEGORIES"),
                activeBucket: ServerId == null ? State.PerformanceBucket : null,
                activeServer: ServerId,
                bucketFilter: PerformanceBucket)
        };
    }

    private async Task RefreshMenu()
    {
        var servers = _menuServers;
        await GenerateMenu();

        if (!ReferenceEquals(servers, _menuServers))
        {
            StateHasChanged();
        }
    }

    // Properties that proxy to State
    public long TotalRankedClients => State?.TotalRankedClients ?? 0;
    public ServerInfo? SelectedServer => State?.SelectedServer;
    public List<TopStatsInfo>? TopPlayers => State?.TopPlayers;

    public SideContextMenuItems MenuItems
    {
        get => State?.MenuItems ?? new SideContextMenuItems();
        set
        {
            if (State != null) State.MenuItems = value;
        }
    }

    /// <summary>
    /// Gets the OpenGraph description with top 3 players.
    /// </summary>
    private string GetOpenGraphDescription()
    {
        var serverName = State?.SelectedServer?.Name.StripColors() ?? AppState.Loc("WEBFRONT_STATS_INDEX_ALL_SERVERS");

        if (State?.TopPlayers == null || State.TopPlayers.Count == 0)
            return $"{serverName} — {State?.TotalRankedClients ?? 0:N0} {AppState.Loc("WEBFRONT_TOP_PLAYERS_SUBTITLE").ToLower()}";

        var topList = State.TopPlayers.Take(3).Select((p, idx) =>
            $"#{idx + 1} {p.Name.StripColors()} ({p.Performance:0} / {p.KDR:0.00})"
        );

        return $"{serverName} — {State.TotalRankedClients:N0} {AppState.Loc("WEBFRONT_STATS_INDEX_RANKED").ToLower()}\n{string.Join("\n", topList)}";
    }

    /// <summary>
    /// Gets the OpenGraph image - top player's rank icon or default.
    /// </summary>
    private string GetOpenGraphImage()
    {
        var topPlayer = State?.TopPlayers.FirstOrDefault();
        return topPlayer?.ZScore != null
            ? $"{NavManager.BaseUri}images/stats/ranks/rank_{topPlayer.ZScore.RankIconIndexForZScore()}.png"
            : $"{NavManager.BaseUri}images/icon.png";
    }
}
