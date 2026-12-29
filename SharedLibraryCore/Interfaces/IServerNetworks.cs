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
    ServerNetworkMember? Locate(EFClient client);

    /// <summary>
    /// Moves a player to another server of their network. Does not check permissions, so the caller has to.
    /// Success means that the network has moved them. <see cref="Events.IManagementEventSubscriptions.ClientMoved"/>
    /// follows when they have arrived.
    /// </summary>
    Task<ServerNetworkResult> MoveAsync(EFClient client, ServerNetworkMember destination, CancellationToken token = default);

    /// <summary>
    /// Sends a message to everyone on one server. Does not check permissions, so the caller has to.
    /// </summary>
    Task<ServerNetworkResult> SayAsync(ServerNetworkMember server, string message, CancellationToken token = default);

    /// <summary>
    /// If a player who is joining was moved there, or null. Never takes longer than a join can wait. IW4MAdmin asks this
    /// itself, and <see cref="Events.IManagementEventSubscriptions.ClientMoved"/> tells of it.
    /// </summary>
    Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token = default);

    /// <summary>
    /// If a player who is gone from a server is on their way to another monitored one, so that they have not
    /// disconnected. IW4MAdmin asks this itself. Never takes longer than a disconnect can wait.
    /// </summary>
    Task<bool> IsMovingAwayAsync(EFClient client, CancellationToken token = default);
}
