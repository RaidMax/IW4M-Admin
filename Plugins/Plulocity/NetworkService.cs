using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using IW4MAdmin.Plugins.Plulocity.Components;
using SharedLibraryCore;
using SharedLibraryCore.Alerts;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.RCon;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// Knows the networks and what is behind them, and asks them for things. Recognises those among the monitored
/// servers by itself. Those that only group servers come from <see cref="NetworkGroups"/>.
/// </summary>
public class NetworkService(ILogger<NetworkService> logger, DefaultSettings defaultSettings)
{
    // a move can take a few seconds to be answered
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LocationTimeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, KnownNetwork> _networks = new();
    private readonly ConcurrentDictionary<string, bool> _updating = new();
    private readonly ConcurrentDictionary<string, bool> _warnings = new();
    private readonly ConcurrentDictionary<string, bool> _silent = new();
    private readonly ConcurrentDictionary<string, Dictionary<EFClient, string>> _places = new();

    // the line that marks a network can be lost with its packet, so it has to be missing more than once
    private const int MissesAllowed = 2;
    private readonly ConcurrentDictionary<string, int> _misses = new();
    private readonly ConcurrentDictionary<string, Server> _marked = new();

    /// <summary>The network that this server or group stands for, or null if it is an ordinary server</summary>
    public KnownNetwork? Find(string? id) => id is null ? null : _networks.GetValueOrDefault(id);

    /// <summary>The network that a server is, or that it is part of</summary>
    public KnownNetwork? FindFor(Server server) => Find(server.Id) ??
        _networks.Values.FirstOrDefault(known => known.Monitored?.Values.Any(member => member.Id == server.Id) ?? false);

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

    /// <summary>
    /// Asks a network about its servers each time its status has been read. What was last known stays if that
    /// fails, as the status already showed that the network itself is up.
    /// </summary>
    public async Task OnStatusReceived(ServerStatusReceiveEvent statusEvent, CancellationToken token)
    {
        if (statusEvent.Server is not Server server || statusEvent.Response is null)
        {
            return;
        }

        if (!PlulocityProtocol.IsNetwork(statusEvent.Response.RawResponse))
        {
            if (_marked.ContainsKey(server.Id) &&
                _misses.AddOrUpdate(server.Id, 1, (_, misses) => misses + 1) > MissesAllowed)
            {
                Forget(server.Id);
            }

            return;
        }

        _misses.TryRemove(server.Id, out _);

        if (_marked.TryAdd(server.Id, server))
        {
            // not known until it answers, and players cannot use the address it is monitored at
            server.JoinAddress = new ServerJoinAddress(null, null);
        }

        if (!_updating.TryAdd(server.Id, true))
        {
            return; // still waiting for the last answer
        }

        try
        {
            if (await ListAsync(server.RemoteConnection, token) is not { } network)
            {
                logger.LogDebug("The reply about the servers of {Server} was incomplete", server.Id);
                return;
            }

            var known = new KnownNetwork(server.Id, network, server, server.RemoteConnection);
            _networks[server.Id] = known;
            AnnounceMoves(known);
            server.StatusText = Summarize(server, network);
            server.JoinAddress = new ServerJoinAddress(network.Address, network.Port);

            if (network.Servers.Any(item => server.Manager.GetServers()?.Any(other => other.Id != server.Id &&
                    KnownNetwork.IsGameAddress(other, item.GameAddress, server.ResolvedIpEndPoint?.Address)) ?? false))
            {
                WarnCountedTwice(server.Manager, network.Name);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not ask {Server} about its servers", server.Id);
        }
        finally
        {
            _updating.TryRemove(server.Id, out _);
        }
    }

    /// <summary>
    /// Nobody joins or leaves when they move behind a network that is monitored as one server, so it is noticed by
    /// where they were when it was last asked.
    /// </summary>
    private void AnnounceMoves(KnownNetwork known)
    {
        var before = _places.GetValueOrDefault(known.Id);
        // by the object, as someone who came back is a new one
        var now = new Dictionary<EFClient, string>(ReferenceEqualityComparer.Instance);
        ServerNetwork? exported = null;

        foreach (var client in known.Host.GetClientsAsList())
        {
            // their slot can have been taken by someone else already
            if (client.IsBot || known.ServerOf(client) is not { } server ||
                known.Network.KnowsIds && !known.IsAmong(server.ClientIds, client))
            {
                continue;
            }

            now[client] = server.Name;

            if (before is null || !before.TryGetValue(client, out var last) || last == server.Name)
            {
                continue;
            }

            exported ??= Export(known);

            if (exported.Servers.FirstOrDefault(item => item.Name == last) is { } from)
            {
                known.Host.Manager.QueueEvent(new ClientMoveEvent
                {
                    Source = known.Host,
                    Client = client,
                    Move = new ClientMove
                    {
                        Network = exported,
                        From = from,
                        To = exported.Servers.First(item => item.Name == server.Name),
                        IsRescue = known.IsAmong(known.Network.RescuedIds ?? [], client)
                    }
                });
            }
        }

        _places[known.Id] = now;
    }

    public Task OnMonitoringStopped(MonitorStopEvent stopEvent, CancellationToken token)
    {
        if (stopEvent.Server is Server server)
        {
            Forget(server.Id);

            if (FindFor(server) is { } group)
            {
                RemoveFrom(group, server);
            }

            Release(server);
        }

        return Task.CompletedTask;
    }

    private void Forget(string serverId)
    {
        if (!_marked.TryRemove(serverId, out var server))
        {
            return;
        }

        _misses.TryRemove(serverId, out _);
        _networks.TryRemove(serverId, out _);
        _places.TryRemove(serverId, out _);
        server.StatusText = null;
        server.JoinAddress = null;
    }

    public void SetGroup(KnownNetwork known)
    {
        _networks[known.Id] = known;
        _silent.TryRemove(known.Id, out _);
    }

    /// <summary>
    /// A network that did not answer is not asked where players are until it answers again. Each of them would wait, and
    /// so would the status of their server
    /// </summary>
    public void SetSilent(string id) => _silent[id] = true;

    public void RemoveGroup(string id)
    {
        if (!_networks.TryRemove(id, out var group))
        {
            return;
        }

        foreach (var server in group.Monitored?.Values ?? [])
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
        var others = group.Monitored?.Where(item => item.Value.Id != server.Id).ToDictionary() ?? [];

        if (others.Count == 0)
        {
            RemoveGroup(group.Id);
            return;
        }

        _networks.TryUpdate(group.Id, group with { Monitored = others, Host = others.Values.First() }, group);
    }

    public void WarnCountedTwice(IManager manager, string network) =>
        Warn(manager, Text.Loc("PLUGINS_PLULOCITY_WARN_TWICE").FormatExt(network));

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
        if (known.Monitored is not null)
        {
            // slots are those of the view, which are not those of the real servers
            return await RequestAsync(known, PlulocityProtocol.MoveCommand(known.IdOf(client), destination.Name), token);
        }

        var result = await RequestAsync(known, PlulocityProtocol.MoveCommand(client.ClientNumber, destination.Name), token);

        if (result.Success && _networks.TryGetValue(known.Id, out var current))
        {
            // shows at once, rather than when the network is next asked
            _networks.TryUpdate(known.Id,
                current with { Network = current.Network.WithClientOn(client.ClientNumber, destination.Name) }, current);
        }

        return result;
    }

    public Task<ServerNetworkResult> SayAsync(KnownNetwork known, GameNetworkServer server, string message,
        CancellationToken token)
    {
        // looks the same as a message to all of the servers
        if (server.IsOnline && known.MonitoredAs(server) is { } monitored)
        {
            monitored.Broadcast(message);
            return Task.FromResult(new ServerNetworkResult(true));
        }

        return RequestAsync(known, PlulocityProtocol.SayCommand(server.Name,
            message.FormatMessageForEngine(known.Host.RconParser.Configuration)), token);
    }

    /// <summary>What is behind a network. Null if the answer is incomplete</summary>
    public static async Task<GameNetwork?> ListAsync(IRConConnection connection, CancellationToken token) =>
        PlulocityProtocol.ReadNetwork(await QueryAsync(connection, PlulocityProtocol.ListCommand, ListTimeout, token));

    /// <summary>Where a player is and was. Null if the network cannot say</summary>
    public async Task<GameNetworkLocation?> LocateAsync(KnownNetwork known, EFClient client, CancellationToken token)
    {
        if (!known.Network.KnowsMoves || _silent.ContainsKey(known.Id))
        {
            return null;
        }

        try
        {
            return PlulocityProtocol.ReadLocation(await QueryAsync(known.Connection,
                PlulocityProtocol.WhereCommand(known.IdOf(client)), LocationTimeout, token));
        }
        catch (Exception ex) when (ex is RConException or NetworkException or ServerException ||
                                   ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            SetSilent(known.Id);
            logger.LogDebug(ex, "{Network} did not say where {Client} is", known.Network.Name, client.ToString());
            return null;
        }
    }

    private async Task<ServerNetworkResult> RequestAsync(KnownNetwork known, string command, CancellationToken token)
    {
        try
        {
            var response = await QueryAsync(known.Connection, command, RequestTimeout, token);
            known.Host.Manager.QueueEvent(new ServerCommandExecuteEvent
            {
                Server = known.Host,
                Source = known.Host,
                Command = command,
                Output = response
            });
            return PlulocityProtocol.ReadResult(response);
        }
        catch (Exception ex) when (ex is RConException or NetworkException or ServerException)
        {
            logger.LogWarning(ex, "{Network} did not answer {Command}", known.Network.Name, command);
            return new ServerNetworkResult(false);
        }
    }

    private static async Task<string[]> QueryAsync(IRConConnection connection, string command, TimeSpan patience,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(patience);
        return await connection.SendQueryAsync(StaticHelpers.QueryType.COMMAND_RESPONSE, command, timeout.Token);
    }
}
