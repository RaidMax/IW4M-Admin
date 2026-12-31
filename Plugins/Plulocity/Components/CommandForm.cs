using System.Security.Claims;
using IW4MAdmin.Plugins.Plulocity.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity.Components;

/// <summary>
/// A form that runs one of the commands as the signed in user, so that the command decides who may
/// </summary>
public abstract class CommandForm : ComponentBase
{
    [Parameter, EditorRequired] public Server Host { get; set; } = default!;

    [Inject] public required NetworkService Networks { get; set; }
    [Inject] public required IRemoteCommandService Commands { get; set; }
    [Inject] public required AuthenticationStateProvider Authentication { get; set; }

    protected bool IsRunning { get; private set; }
    protected bool Succeeded { get; private set; }
    protected string? Result { get; private set; }

    protected async Task RunAsync<TCommand>(int? clientId, params string[] arguments) where TCommand : Command
    {
        if (IsRunning)
        {
            return;
        }

        IsRunning = true;
        Result = null;

        try
        {
            var user = (await Authentication.GetAuthenticationStateAsync()).User;
            int.TryParse(user.FindFirst(ClaimTypes.Sid)?.Value, out var userId);
            var command = Host.Manager.Commands.OfType<TCommand>().First();
            var (succeeded, output) = await Commands.ExecuteWithResult(userId, clientId, command.Name, arguments, Host);
            Succeeded = succeeded;
            Result = string.Join("\n", output.Select(line => line.Response));
        }
        finally
        {
            IsRunning = false;
        }
    }
}
