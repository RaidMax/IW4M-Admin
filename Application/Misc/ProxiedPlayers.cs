#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Application.Misc;

/// <summary>
/// What is different about the players of a server that is behind a proxy: they can be moved to and from other servers,
/// and the game may list them with the proxy's address. Does nothing for any other server.
/// </summary>
public sealed class ProxiedPlayers(IServerNetworks networks, TimeProvider timeProvider, ILogger<ProxiedPlayers> logger)
{
    // as long as a status reply from before they left can take to be dealt with
    private static readonly TimeSpan LateStatusTime = TimeSpan.FromSeconds(15);

    // some networks, such as Docker's, give everyone the address of the proxy for good. Those players must get in too
    private static readonly TimeSpan ProxyAddressPatience = TimeSpan.FromSeconds(30);

    // between two servers they are on neither. The next one tells of them as soon as they are connected to it
    private static readonly TimeSpan ArrivalPatience = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<long, DateTimeOffset> _movedAway = new();
    private readonly Dictionary<long, (EFClient Client, DateTimeOffset At)> _onTheirWay = [];
    private readonly Lock _lock = new(); // someone is taken over by one server only, or has disconnected
    private IW4MServer _server = null!;

    /// <summary>To be called before anything else</summary>
    /// <param name="server">whose players these are</param>
    public void Initialize(IW4MServer server) => _server = server;

    /// <summary>
    /// Finds out if someone who is joining was moved here from another monitored server, and takes them off that one.
    /// Null if this is a new visit
    /// </summary>
    public async Task<ClientMove?> TakeOverAsync(EFClient client)
    {
        _movedAway.TryRemove(client.NetworkId, out _);

        if (client.IsBot)
        {
            return null;
        }

        var move = await networks.DetectMoveAsync(client, _server.Manager.CancellationToken);
        var members = (move?.Network ?? networks.Find(_server))?.Servers ?? [];

        if (move is not null)
        {
            // where they were last seen, which can be before the server they came from if they are quick
            foreach (var member in members.OrderByDescending(member => member.Name == move.From.Name))
            {
                if (member.Monitored is IW4MServer other && other != _server &&
                    other.ProxiedPlayers.TryRelease(client) is { } previous)
                {
                    logger.LogInformation("{Client} was moved here from {Server}", client.ToString(), member.Name);
                    return move with { From = member, PreviousClient = previous };
                }
            }
        }

        // they connected again while they were expected to arrive somewhere
        foreach (var other in members.Select(member => member.Monitored).OfType<IW4MServer>())
        {
            if (other.ProxiedPlayers.TryForget(client.NetworkId) is { } previous)
            {
                await other.ProxiedPlayers.EndVisitAsync(previous);
            }
        }

        return null;
    }

    /// <summary>If someone who is gone from here is on their way to another monitored server</summary>
    public async Task<bool> IsMovingAwayAsync(EFClient client) =>
        !client.IsBot && await networks.IsMovingAwayAsync(client, _server.Manager.CancellationToken);

    /// <summary>
    /// Takes someone off this server without ending their visit, as they are about to arrive on another. If they do not,
    /// they have disconnected after all
    /// </summary>
    /// <returns>false if they are not here any more, as they have arrived already</returns>
    public bool TryAwaitArrival(EFClient client)
    {
        var departure = (Client: client, At: timeProvider.GetUtcNow());

        lock (_lock)
        {
            if (!TryRemove(client))
            {
                return false;
            }

            _movedAway[client.NetworkId] = departure.At;
            _onTheirWay[client.NetworkId] = departure;
        }

        _ = GiveUpLaterAsync(departure);
        return true;
    }

    /// <summary>Takes someone off the list of players</summary>
    /// <returns>false if they are not on it, as they were taken over by another server</returns>
    public bool TryRemove(EFClient client)
    {
        lock (_lock)
        {
            var slot = _server.Clients.FindIndex(current => ReferenceEquals(current, client));

            if (slot < 0)
            {
                return false;
            }

            _server.Clients[slot] = null;
            return true;
        }
    }

    /// <summary>
    /// Hands over someone who has arrived on another server. They can still be on this one: a server that crashed does
    /// not tell that they left, and others can be late
    /// </summary>
    private EFClient? TryRelease(EFClient arrived)
    {
        lock (_lock)
        {
            if (TryForget(arrived.NetworkId) is { } onTheirWay)
            {
                return onTheirWay;
            }

            var current = _server.GetClientsAsList().FirstOrDefault(client =>
                client.NetworkId == arrived.NetworkId && client.GameName == arrived.GameName && client.State != EFClient.ClientState.Unknown);

            if (current is null || !TryRemove(current))
            {
                return null;
            }

            _movedAway[arrived.NetworkId] = timeProvider.GetUtcNow();
            return current;
        }
    }

    private async Task GiveUpLaterAsync((EFClient Client, DateTimeOffset At) departure)
    {
        try
        {
            await Task.Delay(ArrivalPatience, timeProvider, _server.Manager.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            // IW4MAdmin is stopping, so nobody will hear of an arrival
        }

        if (TryForget(departure.Client.NetworkId, departure.At) is { } client)
        {
            logger.LogInformation("{Client} has not arrived anywhere", client.ToString());
            await EndVisitAsync(client);
        }
    }

    /// <summary>Stops waiting for someone</summary>
    /// <param name="networkId">of the client</param>
    /// <param name="since">when they left, or null if that does not matter</param>
    private EFClient? TryForget(long networkId, DateTimeOffset? since = null)
    {
        lock (_lock)
        {
            if (!_onTheirWay.TryGetValue(networkId, out var departure) || since is not null && departure.At != since)
            {
                return null;
            }

            _onTheirWay.Remove(networkId);
            // they did not play while they were on their way
            departure.Client.ConnectionTime += timeProvider.GetUtcNow() - departure.At;
            return departure.Client;
        }
    }

    private async Task EndVisitAsync(EFClient client)
    {
        try
        {
            await _server.EndVisitAsync(client);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not end the visit of {Client}", client.ToString());
        }
    }

    /// <summary>Stops waiting for everyone, as this server is not monitored any more</summary>
    /// <returns>those whose visit has to be ended</returns>
    public IReadOnlyList<EFClient> ForgetAll()
    {
        lock (_lock)
        {
            return _onTheirWay.Keys.ToList().Select(networkId => TryForget(networkId)).OfType<EFClient>().ToList();
        }
    }

    /// <summary>
    /// Forgets the oldest of what happened here. A network shows that of all its servers together, so there it stays
    /// when the last player of this one is moved to another
    /// </summary>
    public void TrimChatHistory()
    {
        var others = OthersOfNetwork();
        var players = _server.ClientNum + others.Sum(other => other.ClientNum);
        var limit = (others.Count == 0 ? players : Math.Max(1, players)) * 5;

        lock (_server.ChatHistory)
        {
            while (_server.ChatHistory.Count > limit)
            {
                _server.ChatHistory.RemoveAt(0);
            }
        }
    }

    /// <summary>The first player on an empty network does not see what happened there before</summary>
    public void OnConnecting(EFClient client)
    {
        var others = OthersOfNetwork();

        if (others.Count == 0 || others.Append(_server)
                .SelectMany(other => other.GetClientsAsList()).Any(other => other.NetworkId != client.NetworkId))
        {
            return;
        }

        foreach (var other in others.Append(_server))
        {
            lock (other.ChatHistory)
            {
                other.ChatHistory.Clear();
            }
        }
    }

    private List<Server> OthersOfNetwork() => networks.Find(_server)?.Servers.Select(member => member.Monitored)
        .OfType<Server>().Where(other => other.Id != _server.Id).ToList() ?? [];

    /// <summary>
    /// The players of a status reply who are on this server, without those it lists from before they were moved away.
    /// None of them has the proxy's address
    /// </summary>
    public IEnumerable<EFClient> FilterStatus(IEnumerable<EFClient> listedClients, IReadOnlyCollection<EFClient> currentClients)
    {
        var clients = listedClients.Where(client => !HasMovedAway(client)).ToList();
        DisregardProxyAddress(clients, currentClients);
        return clients;
    }

    // the game log says so if they come back
    private bool HasMovedAway(EFClient client) => _movedAway.TryGetValue(client.NetworkId, out var movedAt) &&
                                                  timeProvider.GetUtcNow() - movedAt < LateStatusTime;

    /// <summary>
    /// Someone who came through a proxy and is listed with its address has no known address. It is never taken for
    /// theirs, as a ban would hit everyone. If it stays like that, they are let in without one
    /// </summary>
    private void DisregardProxyAddress(List<EFClient> listedClients, IReadOnlyCollection<EFClient> currentClients)
    {
        if (_server.ProxyAddress?.ToString().ConvertToIP() is not { } proxyAddress)
        {
            return;
        }

        foreach (var client in listedClients.Where(client => !client.IsBot && client.IPAddress == proxyAddress))
        {
            var known = currentClients.FirstOrDefault(current => current.NetworkId == client.NetworkId);

            client.IPAddress = null;
            client.IsAddressUnknown = known is not null &&
                                      timeProvider.GetUtcNow().UtcDateTime - known.ConnectionTime >= ProxyAddressPatience;
        }
    }
}
