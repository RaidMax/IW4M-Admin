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

    public IReadOnlyList<NetworkServer> Servers { get; init; } = [];

    /// <summary>If players can be moved with <see cref="Interfaces.IServerNetworks.MoveAsync"/></summary>
    public bool CanMove { get; init; }

    /// <summary>If one server can be messaged with <see cref="Interfaces.IServerNetworks.SayAsync"/></summary>
    public bool CanMessage { get; init; }

    /// <summary>
    /// The network itself, if it is monitored as if it were one server. Everyone on it is a client of this server
    /// then. Null if its servers are monitored instead.
    /// </summary>
    public Server? Monitored { get; init; }

    /// <summary>What to show where a server has its map and gametype</summary>
    public string? DisplayMap { get; init; }
}

/// <summary>One of the servers in a <see cref="ServerNetwork"/></summary>
public sealed record NetworkServer
{
    /// <summary><see cref="ServerNetwork.Id"/> of the network it is in</summary>
    public required string ServerNetworkId { get; init; }

    /// <summary>What it is called within the network, where no other has the same name</summary>
    public required string Name { get; init; }

    /// <summary>Internal name of the map, empty until known</summary>
    public string Map { get; init; } = "";

    /// <summary>Internal name of the gametype, empty until known</summary>
    public string Gametype { get; init; } = "";

    public int ClientCount { get; init; }
    public int MaxClients { get; init; }

    /// <summary>If it is running</summary>
    public bool IsOnline { get; init; }

    /// <summary>If it takes new players</summary>
    public bool IsOpen { get; init; }

    /// <summary>
    /// The server, if it is monitored itself. If not, IW4MAdmin only knows its players when the network is monitored
    /// as one server (<see cref="ServerNetwork.Monitored"/>).
    /// </summary>
    public Server? Monitored { get; init; }
}

/// <summary>What came of a request to a network</summary>
/// <param name="Success">if it was done</param>
/// <param name="Reason">why not, in the network's own words. Empty if it did not say</param>
public sealed record ServerNetworkResult(bool Success, string Reason = "");
