using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using IW4MAdmin.Plugins.Plulocity.Components;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.RCon;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// Knows which of the monitored servers are networks, and what is behind them
/// </summary>
public class NetworkService(ILogger<NetworkService> logger, DefaultSettings defaultSettings)
{
    // a move can take a few seconds to be answered
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(3);

    private readonly ConcurrentDictionary<string, KnownNetwork> _networks = new();
    private readonly ConcurrentDictionary<string, bool> _updating = new();

    // the line that marks a network can be lost with its packet, so it has to be missing more than once
    private const int MissesAllowed = 2;
    private readonly ConcurrentDictionary<string, int> _misses = new();
    private readonly ConcurrentDictionary<string, Server> _marked = new();

    private sealed record KnownNetwork(Server Server, GameNetwork Network);

    /// <summary>The network that passes for this server, or null if it is an ordinary one</summary>
    public GameNetwork? Find(string? serverId) =>
        serverId is not null && _networks.TryGetValue(serverId, out var known) ? known.Network : null;

    /// <summary>The server that stands for a network</summary>
    public Server? FindHost(string serverId) => _networks.TryGetValue(serverId, out var known) ? known.Server : null;

    /// <summary>Which server of the network a player is on, if known</summary>
    public GameNetworkServer? ServerOf(string serverId, int clientId)
    {
        if (!_networks.TryGetValue(serverId, out var known))
        {
            return null;
        }

        var client = known.Server.GetClientsAsList().FirstOrDefault(client => client.ClientId == clientId);
        return client is null ? null : known.Network.ServerOf(client.ClientNumber);
    }

    /// <summary>Map and gametype of a server as players know them</summary>
    public string Describe(Server host, GameNetworkServer server)
    {
        var map = host.Maps.Find(map => map.Name == server.Map)?.Alias ?? server.Map;
        var gametype = defaultSettings.Gametypes?.FirstOrDefault(game => game.Game == host.GameName)?.Gametypes
            ?.FirstOrDefault(gametype => gametype.Name == server.Gametype)?.Alias ?? server.Gametype;
        return string.Join(" \u2022 ", new[] { map, gametype }.Where(text => !string.IsNullOrEmpty(text)));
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
            var network = PlulocityProtocol.ReadNetwork(
                await QueryAsync(server, PlulocityProtocol.ListCommand, ListTimeout, token));

            if (network is null)
            {
                logger.LogDebug("The reply about the servers of {Server} was incomplete", server.Id);
                return;
            }

            _networks[server.Id] = new KnownNetwork(server, network);
            server.DisplayMap = Summarize(server, network);
            server.JoinAddress = new ServerJoinAddress(network.Address, network.Port);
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

    public Task OnMonitoringStopped(MonitorStopEvent stopEvent, CancellationToken token)
    {
        if (stopEvent.Server is not null)
        {
            Forget(stopEvent.Server.Id);
        }

        return Task.CompletedTask;
    }

    private void Forget(string serverId)
    {
        _misses.TryRemove(serverId, out _);
        _networks.TryRemove(serverId, out _);

        if (_marked.TryRemove(serverId, out var server))
        {
            server.DisplayMap = null;
            server.JoinAddress = null;
        }
    }

    /// <summary>What to show where an ordinary server has its map and gametype</summary>
    private string? Summarize(Server host, GameNetwork network)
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

    public async Task<GameNetworkResult> MoveAsync(Server host, EFClient client, GameNetworkServer destination,
        CancellationToken token)
    {
        var result = await RequestAsync(host, PlulocityProtocol.MoveCommand(client.ClientNumber, destination.Name), token);

        if (result.Success && _networks.TryGetValue(host.Id, out var known))
        {
            // shows at once, rather than when the network is next asked
            _networks.TryUpdate(host.Id,
                known with { Network = known.Network.WithClientOn(client.ClientNumber, destination.Name) }, known);
        }

        return result;
    }

    public Task<GameNetworkResult> SayAsync(Server host, GameNetworkServer server, string message,
        CancellationToken token) => RequestAsync(host,
        PlulocityProtocol.SayCommand(server.Name, message.FormatMessageForEngine(host.RconParser.Configuration)), token);

    private async Task<GameNetworkResult> RequestAsync(Server host, string command, CancellationToken token)
    {
        try
        {
            var response = await QueryAsync(host, command, RequestTimeout, token);
            host.Manager.QueueEvent(new ServerCommandExecuteEvent
            {
                Server = host,
                Source = host,
                Command = command,
                Output = response
            });
            return PlulocityProtocol.ReadResult(response);
        }
        catch (Exception ex) when (ex is RConException or NetworkException or ServerException)
        {
            logger.LogWarning(ex, "{Server} did not answer {Command}", host.Id, command);
            return new GameNetworkResult(false);
        }
    }

    private static async Task<string[]> QueryAsync(Server host, string command, TimeSpan patience, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(patience);
        return await host.RemoteConnection.SendQueryAsync(StaticHelpers.QueryType.COMMAND_RESPONSE, command, timeout.Token);
    }
}
