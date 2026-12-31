#nullable enable
namespace SharedLibraryCore.Helpers;

/// <summary>One of the servers in a <see cref="ServerNetwork"/></summary>
public sealed record ServerNetworkMember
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
