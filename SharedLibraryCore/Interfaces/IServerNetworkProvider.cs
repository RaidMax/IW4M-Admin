#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Helpers;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// Tells IW4MAdmin of networks. Register an implementation in <c>RegisterDependencies</c> of a compiled plugin. Others
/// use <see cref="IServerNetworks"/>, which puts all of them together and deals with their failures.
/// </summary>
public interface IServerNetworkProvider
{
    /// <summary>Called often, so it should answer from memory</summary>
    IReadOnlyList<ServerNetwork> GetNetworks();

    /// <summary>
    /// The network this server belongs to or stands for, or null if it is an ordinary one. It has to be known from the
    /// moment the server is monitored, even if nothing else about the network is, or the server is taken for an ordinary one.
    /// </summary>
    ServerNetwork? Find(Server server) => GetNetworks().FirstOrDefault(network => network.Monitored?.Id == server.Id ||
        network.Servers.Any(item => item.Monitored?.Id == server.Id));

    /// <inheritdoc cref="IServerNetworks.Locate"/>
    ServerNetworkMember? Locate(EFClient client);

    /// <summary>
    /// Finds out if a player who joins a monitored server was moved there from another monitored one. Asked before
    /// anyone hears of the join, which waits for the answer. IW4MAdmin raises the event for these moves, and knows who
    /// they were on the other server. A provider raises it itself for players who move behind a network that is
    /// monitored as one server, as nobody joins there.
    /// </summary>
    /// <returns>the move, or null if this is a visit of its own</returns>
    Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token);

    /// <summary>
    /// Finds out if a player who is gone from a monitored server is on their way to another monitored one. False if they
    /// left, or if it is not known: then they have disconnected, and connect to the next server.
    /// </summary>
    Task<bool> IsMovingAwayAsync(EFClient client, CancellationToken token);

    /// <inheritdoc cref="IServerNetworks.MoveAsync"/>
    Task<ServerNetworkResult> MoveAsync(EFClient client, ServerNetworkMember destination, CancellationToken token);

    /// <inheritdoc cref="IServerNetworks.SayAsync"/>
    Task<ServerNetworkResult> SayAsync(ServerNetworkMember server, string message, CancellationToken token);
}
