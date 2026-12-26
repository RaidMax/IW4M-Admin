using Microsoft.AspNetCore.Components;
using SharedLibraryCore;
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
        { IsOnline: false } => Text.Loc("WEBFRONT_PLULOCITY_OFFLINE"),
        { IsOpen: false } => Text.Loc("WEBFRONT_PLULOCITY_CLOSED"),
        _ => null
    };

    private void OpenMessage(Server host, GameNetworkServer server) => Modal.OpenForm<MessageForm>(
        $"{Text.Loc("WEBFRONT_ACTION_LABEL_SUBMIT_MESSAGE")}: {server.Name}", new Dictionary<string, object>
        {
            [nameof(MessageForm.Host)] = host,
            [nameof(MessageForm.ServerName)] = server.Name
        });
}
