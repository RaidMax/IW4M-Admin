using IW4MAdmin.Plugins.Plulocity.Models;
using IW4MAdmin.Plugins.Plulocity.Services;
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
        if (Networks.Find(Model.ServerId) is not { } known)
        {
            return;
        }

        var name = known.FindClient(Model.ClientId)?.Name;
        Modal.OpenForm<MoveForm>($"{Text.Loc("WEBFRONT_PLULOCITY_MOVE_NAME")}: {name?.StripColors()}",
            new Dictionary<string, object>
            {
                [nameof(MoveForm.Host)] = known.Host,
                [nameof(MoveForm.NetworkId)] = known.Id,
                [nameof(MoveForm.ClientId)] = Model.ClientId,
                [nameof(MoveForm.CurrentServer)] = current.Name
            });
    }
}
