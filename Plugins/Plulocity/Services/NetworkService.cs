using System.Collections.Concurrent;
using IW4MAdmin.Plugins.Plulocity.Components;
using IW4MAdmin.Plugins.Plulocity.Link;
using IW4MAdmin.Plugins.Plulocity.Models;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Alerts;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity.Services;

/// <summary>
/// Knows the networks and what is behind them, and asks them for things. They come from <see cref="NetworkGroups"/>.
/// </summary>
public class NetworkService(ILogger<NetworkService> logger, DefaultSettings defaultSettings)
{
    private readonly ConcurrentDictionary<string, KnownNetwork> _networks = new();
    private readonly ConcurrentDictionary<string, bool> _warnings = new();

    /// <summary>The network with this id, or null if there is none</summary>
    public KnownNetwork? Find(string? id) => id is null ? null : _networks.GetValueOrDefault(id);

    /// <summary>The network that a server is part of</summary>
    public KnownNetwork? FindFor(Server server) => Find(server.Id) ??
        _networks.Values.FirstOrDefault(known => known.Monitored.Values.Any(member => member.Id == server.Id));

    public IEnumerable<KnownNetwork> All => _networks.Values;

    /// <summary>A network as the rest of IW4MAdmin knows it</summary>
    public ServerNetwork Export(KnownNetwork known) => known.Describe(Summarize(known.Host, known.Network));

    /// <summary>Which server of the network a player is on, if known</summary>
    public GameNetworkServer? ServerOf(string id, int clientId) =>
        Find(id) is { } known && known.FindClient(clientId) is { } client ? known.ServerOf(client) : null;

    /// <summary>Map and gametype of a server as players know them</summary>
    public string Describe(Server host, GameNetworkServer server)
    {
        var map = host.Maps.Find(map => map.Name == server.Map)?.Alias ?? server.Map;
        var gametype = defaultSettings.Gametypes?.FirstOrDefault(game => game.Game == host.GameName)?.Gametypes
            ?.FirstOrDefault(gametype => gametype.Name == server.Gametype)?.Alias ?? server.Gametype;
        return string.Join(" \u2022 ", new[] { map, gametype }.Where(text => !string.IsNullOrEmpty(text)));
    }

    /// <summary>What to show where an ordinary server has its map and gametype</summary>
    public string? Summarize(Server host, GameNetwork network)
    {
        var online = network.Servers.Count(server => server.IsOnline);

        if (online < network.Servers.Count)
        {
            return Text.Loc("WEBFRONT_PLULOCITY_SERVERS_ONLINE").FormatExt(online, network.Servers.Count);
        }

        return network.Servers.Count switch
        {
            0 => null,
            1 => Describe(host, network.Servers[0]) is { Length: > 0 } description ? description : null,
            _ => Text.Loc("WEBFRONT_PLULOCITY_SERVERS").FormatExt(network.Servers.Count)
        };
    }

    public Task OnMonitoringStopped(MonitorStopEvent stopEvent, CancellationToken token)
    {
        if (stopEvent.Server is Server server)
        {
            if (FindFor(server) is { } group)
            {
                RemoveFrom(group, server);
            }

            Release(server);
        }

        return Task.CompletedTask;
    }

    public void SetGroup(KnownNetwork known) => _networks[known.Id] = known;

    public void RemoveGroup(string id)
    {
        if (!_networks.TryRemove(id, out var group))
        {
            return;
        }

        foreach (var server in group.Monitored.Values)
        {
            Release(server);
        }
    }

    /// <summary>Makes it an ordinary server again</summary>
    public static void Release(Server server)
    {
        server.JoinAddress = null;
        server.ProxyAddress = null;
    }

    /// <summary>The rest stays together</summary>
    private void RemoveFrom(KnownNetwork group, Server server)
    {
        var others = group.Monitored.Where(item => item.Value.Id != server.Id).ToDictionary();

        if (others.Count == 0)
        {
            RemoveGroup(group.Id);
            return;
        }

        _networks.TryUpdate(group.Id, group with { Monitored = others, Host = others.Values.First() }, group);
    }

    /// <summary>Tells the owners once, in the log and the web front</summary>
    public void Warn(IManager manager, string message)
    {
        if (!_warnings.TryAdd(message, true))
        {
            return;
        }

        logger.LogWarning("{Message}", message);
        manager.AlertManager?.AddAlert(new Alert.AlertState
        {
            Category = Alert.AlertCategory.Warning,
            Message = message,
            Source = "Plulocity",
            MinimumPermission = Data.Models.Client.EFClient.Permission.Owner
        });
    }

    public async Task<ServerNetworkResult> MoveAsync(KnownNetwork known, EFClient client, GameNetworkServer destination,
        CancellationToken token)
    {
        if (client.CurrentServer?.Connection is not LinkConnection connection || connection.VisitOf(client) is not { } visit)
        {
            return new ServerNetworkResult(false);
        }

        try
        {
            var outcome = await known.Link.AskAsync(connection.Linked.Name, "move",
                new Move { Connection = visit, To = destination.Name }, token);
            return new ServerNetworkResult(outcome.Outcome == Outcome.Done, outcome.Reason);
        }
        catch (NetworkException ex)
        {
            logger.LogWarning(ex, "Could not move {Client} to {Server} of {Network}", client.ToString(), destination.Name, known.Network.Name);
            return new ServerNetworkResult(false, ex.Message);
        }
    }

    public Task<ServerNetworkResult> SayAsync(KnownNetwork known, GameNetworkServer server, string message)
    {
        // looks the same as a message to all of the servers
        if (!server.IsOnline || known.MonitoredAs(server) is not { } monitored)
        {
            return Task.FromResult(new ServerNetworkResult(false));
        }

        monitored.Broadcast(message);
        return Task.FromResult(new ServerNetworkResult(true));
    }
}
