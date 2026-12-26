using Microsoft.AspNetCore.Components;
using WebCommon.Services;

namespace IW4MAdmin.Plugins.Plulocity.Components;

public partial class ScoreboardServers
{
    [Parameter] public ScoreboardParams Model { get; set; } = default!;

    protected override string ServerId => Model.ServerId;
    protected override PlayerFilter? Players => Model.Players;
}
