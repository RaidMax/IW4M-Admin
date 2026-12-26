#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Helpers;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// The networks IW4MAdmin knows, however they are monitored. Always available: where there are none, there is
/// nothing to find, and requests fail. Nothing here throws because a network cannot be reached.
/// <seealso cref="Events.IManagementEventSubscriptions.ClientMoved"/>
/// </summary>
public interface IServerNetworks
{
    IReadOnlyList<ServerNetwork> GetAll();

    /// <summary>The network this server belongs to or stands for, or null if it is an ordinary one</summary>
    ServerNetwork? Find(Server server);

    /// <summary>The server of a network this player is on, or null if they are on none or it is not known</summary>
    NetworkServer? Locate(EFClient client);

    /// <summary>
    /// Moves a player to another server of their network. Does not check permissions, so the caller has to.
    /// Success means that the network has moved them. <see cref="Events.IManagementEventSubscriptions.ClientMoved"/>
    /// follows when they have arrived.
    /// </summary>
    Task<ServerNetworkResult> MoveAsync(EFClient client, NetworkServer destination, CancellationToken token = default);

    /// <summary>
    /// Sends a message to everyone on one server. Does not check permissions, so the caller has to.
    /// </summary>
    Task<ServerNetworkResult> SayAsync(NetworkServer server, string message, CancellationToken token = default);
}

/// <summary>
/// Tells IW4MAdmin of networks. Register an implementation in <c>RegisterDependencies</c> of a compiled plugin. Others
/// use <see cref="IServerNetworks"/>, which puts all of them together and deals with their failures.
/// </summary>
public interface IServerNetworkProvider
{
    /// <summary>Called often, so it should answer from memory</summary>
    IReadOnlyList<ServerNetwork> GetNetworks();

    /// <inheritdoc cref="IServerNetworks.Locate"/>
    NetworkServer? Locate(EFClient client);

    /// <summary>
    /// Finds out if a player who joins a monitored server was moved there from another monitored one. Asked before
    /// anyone hears of the join, which waits for the answer. IW4MAdmin raises the event for these moves. A provider
    /// raises it itself for players who move behind a network that is monitored as one server, as nobody joins there.
    /// </summary>
    /// <returns>the move, or null if this is a visit of its own</returns>
    Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token);

    /// <inheritdoc cref="IServerNetworks.MoveAsync"/>
    Task<ServerNetworkResult> MoveAsync(EFClient client, NetworkServer destination, CancellationToken token);

    /// <inheritdoc cref="IServerNetworks.SayAsync"/>
    Task<ServerNetworkResult> SayAsync(NetworkServer server, string message, CancellationToken token);
}
