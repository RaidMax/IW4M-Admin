using IW4MAdmin.Plugins.Plulocity.Models;
using Microsoft.AspNetCore.Components;
using SharedLibraryCore;
using SharedLibraryCore.Dtos;
using WebCommon.Services;

namespace IW4MAdmin.Plugins.Plulocity.Components;

public partial class NetworkServers
{
    [Inject] public required IModalService Modal { get; set; }
    [Parameter] public ServerCardParams Model { get; set; } = default!;

    protected override string ServerId => Model.Server.Id;
    protected override PlayerFilter? Players => Model.Players;

    private static string? Status(GameNetworkServer server) => server switch
    {
        { IsUnmanaged: true } => Text.Loc("WEBFRONT_PLULOCITY_UNMANAGED", "no agent"),
        { IsOnline: false } => Text.Loc("WEBFRONT_PLULOCITY_OFFLINE"),
        { IsOpen: false } => Text.Loc("WEBFRONT_PLULOCITY_CLOSED"),
        _ => null
    };

    private const string ButtonClass = "flex items-center justify-center w-6 h-6 rounded shrink-0 text-muted " +
        "hover:bg-surface-hover hover:text-foreground disabled:opacity-40 transition-colors";

    private static ServerCardParams CardOf(Server server) => new()
    {
        Server = new ServerInfo
        {
            Id = server.Id,
            Name = server.Hostname,
            Map = server.CurrentMap?.Alias,
            Game = server.GameCode,
            IsZombieServer = server.IsZombieServer(),
            ZombieRoundNumber = server.ZombieRoundNumber
        }
    };

    private void OpenMessage(KnownNetwork known, GameNetworkServer server) => Modal.OpenForm<MessageForm>(
        $"{Text.Loc("WEBFRONT_ACTION_LABEL_SUBMIT_MESSAGE")}: {server.Name}", new Dictionary<string, object>
        {
            [nameof(MessageForm.Host)] = known.MonitoredAs(server) ?? known.Host,
            [nameof(MessageForm.ServerName)] = server.Name
        });
}
