#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace SharedLibraryCore.Interfaces;

/// <summary>A connection that also carries messages to and from the server's game scripts, so neither side has to poll dvars</summary>
public interface IScriptMessageConnection : IGameServerConnection
{
    /// <summary>
    /// Raised with the channel and the text of a message, in the order in which the scripts sent them and between the events
    /// of the log. Handlers must not take long.
    /// </summary>
    event Action<string, string>? ScriptMessageReceived;

    /// <summary>Leaves a message for the script that reads a channel. It waits there until the script asks for it</summary>
    Task SendScriptMessageAsync(string channel, string text, CancellationToken token);
}
