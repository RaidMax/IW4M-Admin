using Microsoft.AspNetCore.Components;
using SharedLibraryCore;
using WebCommon.Services;

namespace IW4MAdmin.Plugins.Plulocity.Components;

public partial class PlayerServer
{
    [Inject] public required NetworkService Networks { get; set; }
    [Inject] public required IModalService Modal { get; set; }
    [Parameter] public ServerPlayerParams Model { get; set; } = default!;

    private void OpenMove(GameNetworkServer current)
    {
        if (Networks.FindHost(Model.ServerId) is not { } host)
        {
            return;
        }

        var name = host.GetClientsAsList().FirstOrDefault(client => client.ClientId == Model.ClientId)?.Name;
        Modal.OpenForm<MoveForm>($"{Text.Loc("WEBFRONT_PLULOCITY_MOVE_NAME")}: {name?.StripColors()}",
            new Dictionary<string, object>
            {
                [nameof(MoveForm.Host)] = host,
                [nameof(MoveForm.ClientId)] = Model.ClientId,
                [nameof(MoveForm.CurrentServer)] = current.Name
            });
    }
}
