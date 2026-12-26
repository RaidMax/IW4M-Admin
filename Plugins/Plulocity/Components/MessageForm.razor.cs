using IW4MAdmin.Plugins.Plulocity.Commands;
using Microsoft.AspNetCore.Components;

namespace IW4MAdmin.Plugins.Plulocity.Components;

public partial class MessageForm
{
    [Parameter, EditorRequired] public string ServerName { get; set; } = default!;

    private string _message = "";

    private async Task SendAsync()
    {
        await RunAsync<SayServerCommand>(null, ServerName, _message);

        if (Succeeded)
        {
            _message = "";
        }
    }
}
