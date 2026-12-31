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
using SharedLibraryCore.Events.Management;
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
    private readonly HashSet<EFClient> _expected = new(ReferenceEqualityComparer.Instance);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _waiting = [];

    // for all servers, as a move is about two of them. Nothing waits while it holds it
    private static readonly Lock Moves = new();
    private IW4MServer _server = null!;

    /// <summary>To be called before anything else</summary>
    /// <param name="server">whose players these are</param>
    public void Initialize(IW4MServer server) => _server = server;

    /// <summary>
    /// Puts someone who is joining on the list of players. Nobody has heard of them until <see cref="TakeOverAsync"/> is
    /// done, so nobody hears of it if they are gone again before that
    /// </summary>
    public void Expect(EFClient client)
    {
        lock (Moves)
        {
            _server.Clients[client.ClientNumber] = client;
            _expected.Add(client);
        }
    }

    /// <summary>Has their saved client take the place of the one that the server listed</summary>
    /// <returns>false if they are gone again</returns>
    public bool TryReplace(EFClient listed, EFClient saved)
    {
        lock (Moves)
        {
            if (!_expected.Remove(listed))
            {
                return false;
            }

            Expect(saved);
            return true;
        }
    }

    /// <summary>
    /// Finds out if someone who is joining was moved here from another monitored server. If so, they are taken off that
    /// one, go on with their visit here, and everyone is told
    /// </summary>
    /// <returns>if they are still here, and where they came from unless this is a new visit</returns>
    public async Task<(bool IsHere, ClientMove? Move)> TakeOverAsync(EFClient client)
    {
        _movedAway.TryRemove(client.NetworkId, out _);

        if (!client.IsBot && await networks.DetectMoveAsync(client, _server.Manager.CancellationToken) is { } detected)
        {
            // they are here and not there from one moment to the next, whatever the other servers tell meanwhile
            lock (Moves)
            {
                if (!_expected.Contains(client))
                {
                    return (false, null); // whoever has them now goes on with their visit, or it ends if nobody does
                }

                if (TakeFrom(detected, client) is { PreviousClient: { } previous } move)
                {
                    _expected.Remove(client);
                    client.ContinueFrom(previous);
                    _server.Manager.QueueEvent(new ClientMoveEvent { Client = client, Source = _server, Move = move });
                    return (true, move);
                }
            }
        }

        if (!client.IsBot)
        {
            await EndOtherVisitsAsync(client);
        }

        lock (Moves)
        {
            return (_expected.Remove(client), null);
        }
    }

    private ClientMove? TakeFrom(ClientMove move, EFClient client)
    {
        // where they were last seen, which can be before the server they came from if they are quick
        foreach (var member in move.Network.Servers.OrderByDescending(member => member.Name == move.From.Name))
        {
            if (member.Monitored is IW4MServer other && other != _server &&
                other.ProxiedPlayers.TryRelease(client) is { } previous)
            {
                logger.LogInformation("{Client} was moved here from {Server}", client.ToString(), member.Name);
                return move with { From = member, PreviousClient = previous };
            }
        }

        return null;
    }

    /// <summary>They connected again, here or outside their network, while they were expected to arrive somewhere</summary>
    private async Task EndOtherVisitsAsync(EFClient client)
    {
        foreach (var other in _server.Manager.GetServers().OfType<IW4MServer>().Where(other => other.GameName == _server.GameName))
        {
            if (other.ProxiedPlayers.TryForget(client.NetworkId) is { } previous)
            {
                await other.ProxiedPlayers.EndVisitAsync(previous);
            }
        }
    }

    /// <summary>If someone who is gone from here is on their way to another monitored server</summary>
    public async Task<bool> IsMovingAwayAsync(EFClient client) =>
        !client.IsBot && await networks.IsMovingAwayAsync(client, _server.Manager.CancellationToken);

    /// <summary>
    /// Takes someone off this server without ending their visit, as they are about to arrive on another. If they do not,
    /// they have disconnected after all
    /// </summary>
    /// <returns>false if they are not here any more, as they have arrived already, or if nobody is waited for</returns>
    public bool TryAwaitArrival(EFClient client)
    {
        var departure = (Client: client, At: timeProvider.GetUtcNow());

        lock (Moves)
        {
            if (_stopping.IsCancellationRequested || !TryRemove(client))
            {
                return false;
            }

            _movedAway[client.NetworkId] = departure.At;
            _onTheirWay[client.NetworkId] = departure;
            _waiting.RemoveAll(task => task.IsCompleted);
            _waiting.Add(GiveUpLaterAsync(departure));
            return true;
        }
    }

    /// <summary>Takes someone off the list of players</summary>
    /// <returns>
    /// false if there is no visit to end: they are not on it, as they were taken over by another server, or nobody has
    /// heard of them yet
    /// </returns>
    public bool TryRemove(EFClient client)
    {
        lock (Moves)
        {
            var slot = _server.Clients.FindIndex(current => ReferenceEquals(current, client));

            if (slot < 0)
            {
                return false;
            }

            _server.Clients[slot] = null;
            return !_expected.Remove(client);
        }
    }

    /// <summary>
    /// Hands over someone who has arrived on another server. They can still be on this one: a server that crashed does
    /// not tell that they left, and others can be late
    /// </summary>
    private EFClient? TryRelease(EFClient arrived)
    {
        lock (Moves)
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
            await Task.Delay(ArrivalPatience, timeProvider, _stopping.Token);
        }
        catch (OperationCanceledException)
        {
            // nobody would hear of an arrival any more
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
        lock (Moves)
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

    /// <summary>
    /// Ends the visits of those who are on their way, as this server is not monitored any more. They are saved when it
    /// returns
    /// </summary>
    public async Task StopWaitingAsync()
    {
        await _stopping.CancelAsync();
        Task[] waiting;

        lock (Moves)
        {
            waiting = _waiting.ToArray();
        }

        await Task.WhenAll(waiting);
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
    /// Someone who came through a proxy and is listed with its address, or with none, has no known address. The proxy's is
    /// never taken for theirs, as a ban would hit everyone. If it stays like that, they are let in without one
    /// </summary>
    private void DisregardProxyAddress(List<EFClient> listedClients, IReadOnlyCollection<EFClient> currentClients)
    {
        if (_server.ProxyAddress?.ToString().ConvertToIP() is not { } proxyAddress)
        {
            return;
        }

        foreach (var client in listedClients.Where(client => !client.IsBot && (client.IPAddress is null || client.IPAddress == proxyAddress)))
        {
            var known = currentClients.FirstOrDefault(current => current.NetworkId == client.NetworkId);

            client.IPAddress = null;
            client.IsAddressUnknown = known is not null &&
                                      timeProvider.GetUtcNow().UtcDateTime - known.ConnectionTime >= ProxyAddressPatience;
        }
    }
}
