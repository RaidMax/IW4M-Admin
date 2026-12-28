#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// How IW4MAdmin talks to one game server. It says what is wanted and not how, so a server does not have to be controlled
/// over RCON. <see cref="RCon.RConServerConnection"/> is the usual one. For another, see <see cref="IGameServerConnectionProvider"/>.
/// <para>Throws a <see cref="Exceptions.NetworkException"/> when the server cannot be reached.</para>
/// </summary>
public interface IGameServerConnection : IDisposable
{
    /// <summary>
    /// If joins and leaves are raised as events by whoever made this connection, as they happen, and what
    /// <see cref="GetStatusAsync"/> tells is always current. The game log's own joins and leaves are not used then.
    /// </summary>
    bool IsLive { get; }

    /// <summary>For plugins that use RCON directly. Commands sent with it reach the server however it is controlled</summary>
    IRConConnection RemoteConnection { get; }

    /// <summary>The server's log, or null if IW4MAdmin has to find it by the server's settings</summary>
    IGameLogReader? CreateLogReader(IEventParser eventParser);

    /// <summary>Who is on, and which map and gametype are played. Null if that is not known at the moment</summary>
    Task<IStatusResponse?> GetStatusAsync(CancellationToken token);

    /// <param name="command">console text</param>
    /// <param name="token"></param>
    /// <returns>what the server printed</returns>
    Task<string[]> ExecuteCommandAsync(string command, CancellationToken token);

    /// <exception cref="Exceptions.DvarException">there is no such dvar, and no value to fall back to</exception>
    Task<Dvar<T>> GetDvarAsync<T>(string name, T? fallbackValue, CancellationToken token);

    Task SetDvarAsync(string name, object value, CancellationToken token, Action<DateTime>? onSent = null);

    /// <summary>Shows a message to everyone</summary>
    Task SayAsync(string message, CancellationToken token);

    /// <summary>Shows a message to one player</summary>
    Task TellAsync(EFClient client, string message, CancellationToken token);

    Task KickAsync(EFClient client, string reason, CancellationToken token);

    /// <summary>
    /// How a player's own game is set up, such as "rate" and "snaps", by names in any case. It differs between games, and
    /// players can make it say what they like. Without who they are and without anything secret
    /// </summary>
    /// <returns>null if the game does not tell, or they have left</returns>
    Task<IReadOnlyDictionary<string, string>?> GetPlayerSettingsAsync(EFClient client, CancellationToken token);
}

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

/// <summary>
/// Knows how to talk to some servers in another way than over RCON. Register an implementation in
/// <c>RegisterDependencies</c> of a compiled plugin.
/// </summary>
public interface IGameServerConnectionProvider
{
    /// <summary>
    /// Asked each time a server is started, before anything else of it is known but its settings and parsers.
    /// </summary>
    /// <returns>the connection, or null if this server is none of the provider's</returns>
    Task<IGameServerConnection?> ConnectAsync(Server server, ServerConfiguration configuration, CancellationToken token);
}
