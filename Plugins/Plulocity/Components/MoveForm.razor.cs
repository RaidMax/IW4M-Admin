using IW4MAdmin.Plugins.Plulocity.Commands;
using IW4MAdmin.Plugins.Plulocity.Models;
using Microsoft.AspNetCore.Components;

namespace IW4MAdmin.Plugins.Plulocity.Components;

public partial class MoveForm
{
    [Parameter, EditorRequired] public string NetworkId { get; set; } = default!;
    [Parameter, EditorRequired] public int ClientId { get; set; }
    [Parameter, EditorRequired] public string CurrentServer { get; set; } = default!;

    private List<GameNetworkServer> _servers = [];
    private string _destination = "";

    protected override void OnInitialized()
    {
        _servers = Networks.Find(NetworkId)?.Network.Servers
            .Where(server => server is { IsOnline: true, IsOpen: true } && server.Name != CurrentServer).ToList() ?? [];
        _destination = _servers.FirstOrDefault()?.Name ?? "";
    }

    private Task MoveAsync() => RunAsync<MovePlayerCommand>(ClientId, _destination);
}
