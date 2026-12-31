using Data.Models;
using Microsoft.AspNetCore.Components;
using WebfrontCore.Core.Services;

namespace WebfrontCore.Components.Features.Home.Components;

/// <summary>
/// How long everybody played on the servers of a game, or on all servers
/// </summary>
public partial class ServerActivitySparkline
{
    [Inject] public required IWebfrontDataService DataService { get; set; }

    [Parameter] public Reference.Game? Game { get; set; }

    private IReadOnlyList<TimeSpan> _dailyPlaytime = [];

    protected override async Task OnParametersSetAsync() =>
        _dailyPlaytime = await DataService.GetDailyPlaytimeAsync(Game);
}
