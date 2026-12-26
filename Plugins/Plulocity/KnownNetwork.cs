using System.Globalization;
using System.Net;
using SharedLibraryCore;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// A network and how it is watched: either its view is monitored as one server, or its real servers are
/// </summary>
/// <param name="Id">that of the monitored view, or of the group its servers are shown as</param>
/// <param name="Network">what the network last told</param>
/// <param name="Host">the view, or one of the servers. Knows the game, its maps and the manager</param>
/// <param name="Connection">to the view</param>
/// <param name="Monitored">the real servers by their names in the network, or null if the view is monitored</param>
public sealed record KnownNetwork(string Id, GameNetwork Network, Server Host, IRConConnection Connection,
    IReadOnlyDictionary<string, Server>? Monitored = null)
{
    /// <summary>The real server, if it is monitored itself</summary>
    public Server? MonitoredAs(GameNetworkServer server) => Monitored?.GetValueOrDefault(server.Name);

    /// <summary>If anything about its players is known here. Through the view it always is</summary>
    public bool IsMonitored(GameNetworkServer server) => Monitored is null || Monitored.ContainsKey(server.Name);

    /// <summary>Players and slots of one of the servers</summary>
    public (int Clients, int MaxClients) CountOn(GameNetworkServer server) => MonitoredAs(server) is { } monitored
        ? (monitored.ClientNum, monitored.MaxClients)
        : (server.ClientNumbers.Count, server.MaxClients);

    /// <summary>A player on the network. On two servers during a move, so the one they joined last</summary>
    public EFClient? FindClient(int clientId) => (Monitored?.Values ?? [Host])
        .SelectMany(server => server.GetClientsAsList()).Where(client => client.ClientId == clientId)
        .MaxBy(client => client.ConnectionTime);

    /// <summary>Which of the servers a player is on, if known</summary>
    public GameNetworkServer? ServerOf(EFClient client)
    {
        if (Monitored is null)
        {
            return Network.ServerOf(client.ClientNumber);
        }

        var name = Monitored.FirstOrDefault(server => server.Value.Id == client.CurrentServer?.Id).Key;
        return Network.Servers.FirstOrDefault(server => server.Name == name);
    }

    /// <summary>A player's id as the network knows it, which is that of their server's log</summary>
    public string IdOf(EFClient client)
    {
        var style = (client.CurrentServer ?? Host).EventParser.Configuration.GuidNumberStyle;

        // as the network wrote it, if it has them already
        return Network.Servers.SelectMany(server => server.ClientIds)
                   .FirstOrDefault(id => id.Length > 0 && id.ConvertGuidToLong(style) == client.NetworkId)
               ?? (style == NumberStyles.Integer
                   ? client.NetworkId.ToString(CultureInfo.InvariantCulture)
                   : client.NetworkId.ToString("x16"));
    }

    /// <summary>If a server is monitored at this address</summary>
    public static bool IsAt(Server server, string address) => address.Length > 0 &&
        (string.Equals(server.Id, address, StringComparison.OrdinalIgnoreCase) ||
         server.ResolvedIpEndPoint?.ToString() == address);

    /// <summary>
    /// If a server is monitored where the proxy says that it reaches it. A loopback address says nothing, unless the
    /// proxy is on this machine too.
    /// </summary>
    public static bool IsGameAddress(Server server, string address, IPAddress? proxy) =>
        IPEndPoint.TryParse(address, out var endPoint) &&
        (!IPAddress.IsLoopback(endPoint.Address) || proxy is not null && IPAddress.IsLoopback(proxy)) &&
        IsAt(server, address);
}
