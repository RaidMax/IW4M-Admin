using Data.Models.Client;
using IW4MAdmin.Plugins.Plulocity.Services;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity.Commands;

/// <summary>
/// Sends a message to everyone on one server of the network
/// </summary>
public class SayServerCommand : Command
{
    private readonly NetworkService _networks;

    public SayServerCommand(CommandConfiguration config, ITranslationLookup translationLookup, NetworkService networks)
        : base(config, translationLookup)
    {
        _networks = networks;
        Name = "sayserver";
        Description = _translationLookup["PLUGINS_PLULOCITY_SAY_DESC"];
        Alias = "ss";
        Category = CommandCategories.Chat;
        Permission = EFClient.Permission.Moderator;
        RequiresTarget = false;
        Arguments =
        [
            new CommandArgument { Name = _translationLookup["PLUGINS_PLULOCITY_ARGS_SERVER"], Required = true },
            new CommandArgument { Name = _translationLookup["COMMANDS_ARGS_MESSAGE"], Required = true }
        ];
    }

    public override async Task ExecuteAsync(GameEvent gameEvent)
    {
        if (_networks.FindFor(gameEvent.Owner) is not { Network: { CanControl: true } network } known)
        {
            gameEvent.Fail(_translationLookup["PLUGINS_PLULOCITY_UNAVAILABLE"]);
            return;
        }

        var words = gameEvent.Data.Trim().Split(' ', 2);
        if (network.FindServer(words[0]) is not { } destination)
        {
            gameEvent.Fail(_translationLookup["PLUGINS_PLULOCITY_UNKNOWN_SERVER"]
                .FormatExt(string.Join(", ", network.Servers.Select(server => server.Name))));
            return;
        }

        var message = _translationLookup["COMMANDS_SAY_FORMAT"].FormatExt(gameEvent.Origin.Name, words[1].Trim());
        var result = await _networks.SayAsync(known, destination, message);
        if (result.Success)
        {
            gameEvent.Origin.Tell(_translationLookup["COMMANDS_SAY_SUCCESS"]);
            return;
        }

        gameEvent.Fail(_translationLookup["PLUGINS_PLULOCITY_SAY_FAIL"].FormatExt(destination.Name), result.Reason);
    }
}
