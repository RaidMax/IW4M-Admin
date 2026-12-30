using Data.Models;
using Microsoft.AspNetCore.Components;
using SharedLibraryCore.Dtos;
using WebfrontCore.Core.Services;

namespace WebfrontCore.Components.Features.Servers.Components;

public partial class ServerList
{
    [Parameter] public Reference.Game? Game { get; set; }
    private List<ServerInfo>? _servers;
    private List<ServerInfo>? _renderedServers;
    private Reference.Game? _lastGame;
    [Inject] public required ILogger<ServerList> Logger { get; set; }

    protected override async Task OnParametersSetAsync()
    {
        // Only reload if game filter changed
        if (_servers == null || _lastGame != Game)
        {
            _lastGame = Game;
            try
            {
                _servers = await DataService.GetServerCardsAsync(Game);
            }
            catch (Exception ex)
            {
                Logger.LogError("[ServerList] ERROR in OnParametersSetAsync: {Ex}", ex);
            }
        }
    }

    // The cards refresh themselves, and rendering the list again would put back what they showed when it was loaded
    protected override bool ShouldRender()
    {
        if (ReferenceEquals(_renderedServers, _servers))
        {
            return false;
        }

        _renderedServers = _servers;
        return true;
    }

    /// <summary>Adds the cards of new servers and removes those of servers that are gone</summary>
    public async Task RefreshAsync()
    {
        var game = Game;
        var servers = await (_servers ?? []).FollowAsync(DataService.GetServerCardIds(game),
            () => DataService.GetServerCardsAsync(game));

        // another game was picked in the meantime
        if (game != Game)
        {
            return;
        }

        _servers = servers;
        StateHasChanged();
    }

    private void OpenChat(string serverId)
    {
        ActionService.OpenAction("Chat", serverId: serverId, targetId: null, meta: string.Empty);
    }
}
