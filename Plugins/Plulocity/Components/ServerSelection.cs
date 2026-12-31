using IW4MAdmin.Plugins.Plulocity.Models;
using IW4MAdmin.Plugins.Plulocity.Services;
using Microsoft.AspNetCore.Components;
using WebCommon.Services;

namespace IW4MAdmin.Plugins.Plulocity.Components;

/// <summary>
/// The servers of a network, of which one can be chosen to show only its players
/// </summary>
public abstract class ServerSelection : ComponentBase
{
    [Inject] public required NetworkService Networks { get; set; }

    protected abstract string ServerId { get; }
    protected abstract PlayerFilter? Players { get; }

    protected bool IsSelected(GameNetworkServer server) => Players?.Selected == server.Name;

    protected void Toggle(GameNetworkServer server)
    {
        if (IsSelected(server))
        {
            Players?.Clear();
            return;
        }

        // asked again on every render, so it keeps up with players who move
        var (networks, serverId, name) = (Networks, ServerId, server.Name);
        Players?.Select(name, clientId => networks.ServerOf(serverId, clientId)?.Name == name);
    }

    protected override void OnParametersSet()
    {
        // nobody could undo a choice that is no longer there
        if (Players?.Selected is { } selected &&
            Networks.Find(ServerId)?.Network.Servers.Any(server => server.Name == selected) != true)
        {
            Players.Clear();
        }
    }

    protected static string StatusColor(GameNetworkServer server) => server switch
    {
        { IsOnline: false } => "bg-error",
        { IsOpen: false } => "bg-warning",
        _ => "bg-success"
    };
}
