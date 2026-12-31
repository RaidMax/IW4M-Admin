using System.Net;
using IW4MAdmin.Plugins.Plulocity.Link;
using SharedLibraryCore;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Helpers;

namespace IW4MAdmin.Plugins.Plulocity.Models;

/// <summary>
/// A network and those of its servers that are monitored
/// </summary>
/// <param name="Id">that of the group its servers are shown as</param>
/// <param name="Network">what the network last told</param>
/// <param name="Host">one of the servers. Knows the game, its maps and the manager</param>
/// <param name="Link">the connection with its proxy</param>
/// <param name="Monitored">the servers by their names in the network</param>
public sealed record KnownNetwork(string Id, GameNetwork Network, Server Host, NetworkLink Link,
    IReadOnlyDictionary<string, Server> Monitored)
{
    public Server? MonitoredAs(GameNetworkServer server) => Monitored.GetValueOrDefault(server.Name);

    /// <summary>If anything about its players is known here</summary>
    public bool IsMonitored(GameNetworkServer server) => Monitored.ContainsKey(server.Name);

    /// <summary>Players and slots of one of the servers</summary>
    public (int Clients, int MaxClients) CountOn(GameNetworkServer server) => MonitoredAs(server) is { } monitored
        ? (monitored.ClientNum, monitored.MaxClients)
        : (0, server.MaxClients);

    /// <summary>A player on the network. On two servers during a move, so the one they joined last</summary>
    public EFClient? FindClient(int clientId) => Monitored.Values
        .SelectMany(server => server.GetClientsAsList()).Where(client => client.ClientId == clientId)
        .MaxBy(client => client.ConnectionTime);

    /// <summary>Which of the servers a player is on, if known</summary>
    public GameNetworkServer? ServerOf(EFClient client)
    {
        var name = Monitored.FirstOrDefault(server => server.Value.Id == client.CurrentServer?.Id).Key;
        return Network.Servers.FirstOrDefault(server => server.Name == name);
    }

    /// <summary>This network as the rest of IW4MAdmin knows it</summary>
    /// <param name="statusText">what to show in place of its map</param>
    public ServerNetwork Describe(string? statusText) => new()
    {
        Id = Id,
        Name = Network.Name,
        CanMove = Network.CanControl,
        CanMessage = Network.CanControl,
        StatusText = statusText,
        JoinAddress = new ServerJoinAddress(Network.Address, Network.Port),
        Servers = Network.Servers.Select(server =>
        {
            var (clients, maxClients) = CountOn(server);
            return new ServerNetworkMember
            {
                ServerNetworkId = Id,
                Name = server.Name,
                Map = server.Map,
                Gametype = server.Gametype,
                ClientCount = clients,
                MaxClients = maxClients,
                IsOnline = server.IsOnline,
                IsOpen = server.IsOpen,
                Monitored = MonitoredAs(server)
            };
        }).ToList()
    };

    /// <summary>
    /// What IW4MAdmin knows a server by: the address that the proxy has for it. What is on the proxy's own machine to the
    /// proxy is on that machine from here.
    /// </summary>
    public static IPEndPoint? GameEndPoint(string address, IPAddress? proxy) =>
        !IPEndPoint.TryParse(address, out var endPoint) || endPoint.Port == 0 ? null
        : !IPAddress.IsLoopback(endPoint.Address) ? endPoint
        : proxy is null ? null
        : new IPEndPoint(proxy, endPoint.Port);
}
