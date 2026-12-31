using Data.Models.Client;
using IW4MAdmin.Plugins.Plulocity.Services;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity.Commands;

/// <summary>
/// Moves a player to another server of the network they are on
/// </summary>
public class MovePlayerCommand : Command
{
    private readonly NetworkService _networks;

    public MovePlayerCommand(CommandConfiguration config, ITranslationLookup translationLookup, NetworkService networks)
        : base(config, translationLookup)
    {
        _networks = networks;
        Name = "moveplayer";
        Description = _translationLookup["PLUGINS_PLULOCITY_MOVE_DESC"];
        Alias = "mv";
        Category = CommandCategories.Players;
        Permission = EFClient.Permission.Moderator;
        RequiresTarget = true;
        Arguments =
        [
            new CommandArgument { Name = _translationLookup["COMMANDS_ARGS_PLAYER"], Required = true },
            new CommandArgument { Name = _translationLookup["PLUGINS_PLULOCITY_ARGS_SERVER"], Required = true }
        ];
    }

    public override async Task ExecuteAsync(GameEvent gameEvent)
    {
        var host = gameEvent.Target.CurrentServer ?? gameEvent.Owner;

        if (_networks.FindFor(host) is not { Network: { CanControl: true } network } known)
        {
            gameEvent.Fail(_translationLookup["PLUGINS_PLULOCITY_UNAVAILABLE"]);
            return;
        }

        var target = host.GetClientsAsList().FirstOrDefault(client => client.ClientId == gameEvent.Target.ClientId);
        if (target is null)
        {
            gameEvent.Fail(_translationLookup["COMMAND_TARGET_NOTFOUND"]);
            return;
        }

        if (network.FindServer(gameEvent.Data.Trim()) is not { } destination)
        {
            gameEvent.Fail(_translationLookup["PLUGINS_PLULOCITY_UNKNOWN_SERVER"]
                .FormatExt(string.Join(", ", network.Servers.Select(server => server.Name))));
            return;
        }

        var result = await _networks.MoveAsync(known, target, destination, host.Manager.CancellationToken);
        if (result.Success)
        {
            gameEvent.Origin.Tell(_translationLookup["PLUGINS_PLULOCITY_MOVE_SUCCESS"]
                .FormatExt(target.Name, destination.Name));
            return;
        }

        gameEvent.Fail(_translationLookup["PLUGINS_PLULOCITY_MOVE_FAIL"].FormatExt(target.Name, destination.Name),
            result.Reason);
    }
}
