#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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

    private readonly ConcurrentDictionary<long, DateTimeOffset> _movedAway = new();
    private IW4MServer _server = null!;

    /// <summary>To be called before anything else</summary>
    /// <param name="server">whose players these are</param>
    public void Initialize(IW4MServer server) => _server = server;

    /// <summary>
    /// Finds out if someone who is joining was moved here, before anyone hears of the join: whoever does has to know
    /// if this is a new visit
    /// </summary>
    public async Task OnArrivedAsync(EFClient client)
    {
        client.MoveInfo = client.IsBot ? null : await networks.DetectMoveAsync(client, _server.Manager.CancellationToken);
        _movedAway.TryRemove(client.NetworkId, out _);

        if (client.MoveInfo is not { } move)
        {
            return;
        }

        logger.LogInformation("{Client} was moved here from {Server}", client.ToString(), move.From.Name);

        if (move.PreviousClient is not { } previous)
        {
            return;
        }

        // enough to know that they had been moved there too, or each move would hold on to all before
        if (previous.MoveInfo is not null)
        {
            previous.MoveInfo = previous.MoveInfo with { PreviousClient = null };
        }

        // only now, as those who hear of them leaving have to be able to see that they were moved
        // Never on this server: it would hide someone who is here
        if (previous.CurrentServer is IW4MServer other && other != _server)
        {
            other.ProxiedPlayers.OnMovedAway(previous);
        }
    }

    /// <summary>
    /// Takes a player off this server who is known to be on another one now. A server that crashed does not tell
    /// that they left, and they would count on both until it is given up on.
    /// </summary>
    private void OnMovedAway(EFClient client)
    {
        _movedAway[client.NetworkId] = timeProvider.GetUtcNow();

        if (!_server.GetClientsAsList().Any(current => ReferenceEquals(current, client)))
        {
            return;
        }

        _server.Manager.AddEvent(new GameEvent
        {
            Type = GameEvent.EventType.PreDisconnect,
            Origin = client,
            Owner = _server,
            Source = GameEvent.EventSource.Status
        });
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

        if (client.MoveInfo is not null || others.Count == 0 || others.Append(_server)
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
