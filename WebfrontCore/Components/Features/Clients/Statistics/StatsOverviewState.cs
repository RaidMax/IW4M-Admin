using IW4MAdmin.Plugins.Stats.Web.Dtos;
using SharedLibraryCore.Dtos;

namespace WebfrontCore.Components.Features.Clients.Statistics;

/// <summary>
/// What <see cref="StatsOverview"/> keeps between prerendering and the interactive render
/// </summary>
public class StatsOverviewState
{
    public long TotalRankedClients { get; set; }
    public ServerInfo? SelectedServer { get; set; }
    public List<TopStatsInfo> TopPlayers { get; set; } = [];
    public string? ServerId { get; set; }
    /// <summary>The bucket in the address, before one was picked for a bare visit.</summary>
    public string? RequestedBucket { get; set; }
    public string? PerformanceBucket { get; set; }
    public SideContextMenuItems? MenuItems { get; set; }
    public bool HasMore { get; set; } = true;

    /// <summary>
    /// Ranking-history rows consumed so far for the current filter. Server-side
    /// chunk-fill means this advances faster than <see cref="TopPlayers"/>.Count
    /// when the stats join filters rejects rows. Pass as the next request's
    /// <c>offset</c> to skip already-walked rows.
    /// </summary>
    public int NextOffset { get; set; }
}
