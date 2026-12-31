using System.Net;

namespace IW4MAdmin.Plugins.Plulocity.Models;

/// <summary>
/// Several game servers behind a proxy. Players move between them without reconnecting.
/// </summary>
/// <param name="Name">what players know the network as</param>
/// <param name="CanControl">if IW4MAdmin may do more than watch, such as move players</param>
/// <param name="Servers">the servers in the network</param>
/// <param name="Port">where players connect</param>
/// <param name="Address">where players connect, or null if any address of the proxy will do</param>
/// <param name="Game">which game it is, by the proxy's name for it</param>
public sealed record GameNetwork(string Name, bool CanControl, IReadOnlyList<GameNetworkServer> Servers, int? Port = null,
    string? Address = null, string Game = "")
{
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
}

/// <summary>One of the servers in a <see cref="GameNetwork"/></summary>
/// <param name="Name">name within the network</param>
/// <param name="Map">internal map name, empty until known</param>
/// <param name="Gametype">internal gametype name, empty until known</param>
/// <param name="MaxClients">how many players fit</param>
/// <param name="IsOnline">if the server is running</param>
/// <param name="IsOpen">if the server takes new players</param>
/// <param name="IsDefault">if players end up here by default</param>
/// <param name="GameAddress">where the proxy reaches it</param>
/// <param name="ProxyAddress">the proxy's own address as this server sees it, null if it is not known yet</param>
/// <param name="IsUnmanaged">it runs without its agent, so nothing about it is known and nobody on it can be kicked</param>
public sealed record GameNetworkServer(string Name, string Map, string Gametype, int MaxClients, bool IsOnline,
    bool IsOpen, bool IsDefault, string GameAddress, IPAddress? ProxyAddress = null, bool IsUnmanaged = false);
