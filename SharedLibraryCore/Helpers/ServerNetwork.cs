#nullable enable
using System.Collections.Generic;

namespace SharedLibraryCore.Helpers;

/// <summary>
/// Several servers of one game that players reach as one and move between without connecting again.
/// This is how things stood when it was asked for: ask again rather than keep it.
/// </summary>
public sealed record ServerNetwork
{
    /// <summary>Stays the same for as long as the network is known</summary>
    public required string Id { get; init; }

    /// <summary>What players know the network as</summary>
    public required string Name { get; init; }

    /// <summary>Where players connect to it, and to each of its servers. Not known until the network has said so</summary>
    public ServerJoinAddress JoinAddress { get; init; } = new(null, null);

    public IReadOnlyList<ServerNetworkMember> Servers { get; init; } = [];

    /// <summary>If players can be moved with <see cref="Interfaces.IServerNetworks.MoveAsync"/></summary>
    public bool CanMove { get; init; }

    /// <summary>If one server can be messaged with <see cref="Interfaces.IServerNetworks.SayAsync"/></summary>
    public bool CanMessage { get; init; }

    /// <summary>
    /// The network itself, if it is monitored as if it were one server. Everyone on it is a client of this server
    /// then. Null if its servers are monitored instead.
    /// </summary>
    public Server? Monitored { get; init; }

    /// <summary>What to show where a server has its map and gametype, such as "3 servers"</summary>
    public string? StatusText { get; init; }
}
