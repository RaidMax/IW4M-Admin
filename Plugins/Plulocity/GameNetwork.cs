using System.Net;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// Several game servers behind a proxy that passes for one server. Players move between them without reconnecting.
/// </summary>
/// <param name="Name">what players know the network as</param>
/// <param name="CanMove">if players can be moved from here</param>
/// <param name="CanMessage">if a single server can be messaged</param>
/// <param name="Servers">the servers in the network</param>
/// <param name="Port">where players connect, or null if the proxy is too old to say</param>
/// <param name="Address">where players connect, or null if any address of the proxy will do</param>
/// <param name="KnowsIds">if players can be named by their id, and not only by their slot</param>
/// <param name="KnowsMoves">if it can say where a player is and was</param>
/// <param name="RescuedIds">ids of players it moved in the last minute because their server went away</param>
/// <param name="Game">which game it is, by the proxy's name for it</param>
/// <param name="HasLogs">if the proxy hands out the logs of its servers</param>
public sealed record GameNetwork(string Name, bool CanMove, bool CanMessage, IReadOnlyList<GameNetworkServer> Servers,
    int? Port = null, string? Address = null, bool KnowsIds = false, bool KnowsMoves = false,
    IReadOnlyList<string>? RescuedIds = null, string Game = "", bool HasLogs = false)
{
    /// <summary>The server the player in this slot is on, if known</summary>
    public GameNetworkServer? ServerOf(int clientNumber) =>
        Servers.FirstOrDefault(server => server.ClientNumbers.Contains(clientNumber));

    /// <summary>Finds a server by its name, or by the start of it if only one matches</summary>
    public GameNetworkServer? FindServer(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var exact = Servers.FirstOrDefault(server => server.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var matches = Servers.Where(server => server.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>The same network once a player has moved, to use until it is next asked</summary>
    public GameNetwork WithClientOn(int clientNumber, string serverName) => this with
    {
        Servers = Servers.Select(server =>
        {
            var others = server.ClientNumbers.Where(number => number != clientNumber);
            return server with
            {
                ClientNumbers = (server.Name == serverName ? others.Append(clientNumber) : others).ToList()
            };
        }).ToList()
    };
}

/// <summary>One of the servers in a <see cref="GameNetwork"/></summary>
/// <param name="Name">name within the network</param>
/// <param name="Map">internal map name, empty until known</param>
/// <param name="Gametype">internal gametype name, empty until known</param>
/// <param name="MaxClients">how many players fit</param>
/// <param name="IsOnline">if the server is running</param>
/// <param name="IsOpen">if the server takes new players</param>
/// <param name="IsDefault">if players end up here by default</param>
/// <param name="ClientNumbers">slots of its players, the same as in the network's status</param>
/// <param name="GameAddress">where the proxy reaches it, empty if the proxy does not say</param>
/// <param name="ClientIds">ids of its players as in the server's own log, empty if the proxy does not say</param>
/// <param name="ProxyAddress">the proxy's own address as this server sees it, null if the proxy does not say</param>
public sealed record GameNetworkServer(string Name, string Map, string Gametype, int MaxClients, bool IsOnline,
    bool IsOpen, bool IsDefault, IReadOnlyList<int> ClientNumbers, string GameAddress, IReadOnlyList<string> ClientIds,
    IPAddress? ProxyAddress = null);

/// <summary>Where a player is, as the network tells it</summary>
/// <param name="IsOnNetwork">if the network knows them</param>
/// <param name="Server">the server they are on</param>
/// <param name="From">the server they were moved from in the last minute, empty if they were not</param>
/// <param name="IsRescue">if they were moved because that server went away</param>
public sealed record GameNetworkLocation(bool IsOnNetwork, string Server, string From, bool IsRescue);
