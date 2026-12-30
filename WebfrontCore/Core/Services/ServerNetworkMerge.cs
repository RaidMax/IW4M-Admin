using SharedLibraryCore.Dtos;
using SharedLibraryCore.Helpers;
using WebfrontCore.Components.Features.Servers.Models;

namespace WebfrontCore.Core.Services;

/// <summary>
/// Makes one server of the monitored ones in a <see cref="ServerNetwork"/>, to show them on one card
/// </summary>
public static class ServerNetworkMerge
{
    private const int ChatMessages = 32;

    /// <summary>How far apart the two servers may tell of the same move</summary>
    private static readonly TimeSpan MoveTime = TimeSpan.FromMinutes(1);

    /// <summary>The servers to show together. None if the network itself is monitored as a server</summary>
    public static List<string> MonitoredIds(ServerNetwork network) =>
        network.Servers.Select(server => server.Monitored?.Id).OfType<string>().ToList();

    /// <summary>Puts each network where the first of its servers was, and takes its servers out</summary>
    public static List<ServerInfo> Cards(IReadOnlyList<ServerInfo> servers, IEnumerable<ServerNetwork> networks,
        TimeSpan historyInterval) =>
        Cards(servers, networks, server => server.Id, (network, members) => Merge(network, members, historyInterval));

    /// <summary>The ids of the cards that these servers have</summary>
    public static List<string> CardIds(IReadOnlyList<string> serverIds, IEnumerable<ServerNetwork> networks) =>
        Cards(serverIds, networks, id => id, (network, _) => network.Id);

    private static List<T> Cards<T>(IReadOnlyList<T> servers, IEnumerable<ServerNetwork> networks, Func<T, string> idOf,
        Func<ServerNetwork, List<T>, T> merge)
    {
        var cards = servers.ToList();

        foreach (var network in networks)
        {
            // one server is best shown as what it is
            if (network.Servers.Count == 1)
            {
                continue;
            }

            var ids = MonitoredIds(network);
            var members = cards.Where(server => ids.Contains(idOf(server))).ToList();
            if (members.Count == 0)
            {
                continue;
            }

            cards[cards.IndexOf(members[0])] = merge(network, members);
            cards.RemoveAll(members.Contains);
        }

        return cards;
    }

    public static ServerInfo Merge(ServerNetwork network, IReadOnlyList<ServerInfo> members, TimeSpan historyInterval)
    {
        var first = members[0];
        var players = members.SelectMany(server => server.Players ?? []).ToList();
        // who changes servers can be on both for a moment
        var once = players.OrderByDescending(player => player.LastConnection).DistinctBy(player => player.ClientId).ToList();

        return new ServerInfo
        {
            Id = network.Id,
            Name = network.Name,
            Game = first.Game,
            Map = first.Map,
            StatusText = network.StatusText ?? string.Empty,
            ClientCount = Math.Max(0, members.Sum(server => server.ClientCount) - (players.Count - once.Count)),
            MaxClients = members.Sum(server => server.MaxClients),
            PrivateClientSlots = members.Sum(server => server.PrivateClientSlots),
            Players = once,
            ChatHistory = Activity(network, members),
            ClientHistory = new ClientHistoryInfo
            {
                ClientCounts = History(members.Select(server => server.ClientHistory?.ClientCounts ?? []).ToList(),
                    historyInterval)
            },
            Online = members.Any(server => server.Online),
            IPAddress = first.IPAddress,
            Port = first.Port,
            ExternalIPAddress = first.ExternalIPAddress,
            JoinPort = first.JoinPort,
            ResolvedExternalIPAddress = first.ResolvedExternalIPAddress,
            ConnectProtocolUrl = first.ConnectProtocolUrl,
            IsPasswordProtected = first.IsPasswordProtected
        };
    }

    /// <summary>What happened on all of them. Someone who was moved has not left, though the server they were on says so</summary>
    private static List<ChatInfo> Activity(ServerNetwork network, IReadOnlyList<ServerInfo> members)
    {
        var all = members.SelectMany(server => server.ChatHistory ?? []).OrderBy(chat => chat.Time).ToList();

        foreach (var move in all.Where(chat => chat.MovedFrom is not null).ToList())
        {
            var from = network.Servers.FirstOrDefault(server => server.Name == move.MovedFrom)?.Monitored?.Id;
            var left = members.FirstOrDefault(server => server.Id == from)?.ChatHistory?
                .Where(chat => chat.ClientId == move.ClientId && chat.Message == "DISCONNECTED" && all.Contains(chat) &&
                               (chat.Time - move.Time).Duration() < MoveTime)
                .MinBy(chat => (chat.Time - move.Time).Duration());
            if (left is not null)
            {
                all.Remove(left);
            }
        }

        return all.TakeLast(ChatMessages).ToList();
    }

    public static ScoreboardInfo Merge(ServerNetwork network, IReadOnlyList<ScoreboardInfo> members) => new()
    {
        ServerId = network.Id,
        ServerName = network.Name,
        GameCode = members[0].GameCode,
        MapName = network.StatusText ?? string.Empty,
        OrderByKey = members[0].OrderByKey,
        ShouldOrderDescending = members[0].ShouldOrderDescending,
        ClientInfo = members.SelectMany(member => member.ClientInfo).DistinctBy(client => client.ClientId).ToList()
    };

    /// <summary>
    /// Adds up player counts that were taken at different moments. A server that has none for an interval counts as
    /// it did in the one before, as the moments drift apart.
    /// </summary>
    public static List<ClientCountSnapshot> History(IReadOnlyList<List<ClientCountSnapshot>> histories, TimeSpan interval)
    {
        var ticks = Math.Max(interval.Ticks, TimeSpan.TicksPerMinute);
        var byInterval = histories.Select(history => history.GroupBy(item => item.Time.Ticks / ticks)
            .ToDictionary(items => items.Key, items => items.Last())).ToList();

        return byInterval.SelectMany(history => history.Keys).Distinct().Order().Select(number =>
        {
            var counted = byInterval
                .Select(history => history.GetValueOrDefault(number) ?? history.GetValueOrDefault(number - 1))
                .OfType<ClientCountSnapshot>().ToList();

            return new ClientCountSnapshot
            {
                Time = byInterval.Select(history => history.GetValueOrDefault(number)).OfType<ClientCountSnapshot>()
                    .Max(item => item.Time),
                ClientCount = counted.Sum(item => item.ClientCount),
                ConnectionInterrupted = counted.All(item => item.ConnectionInterrupted),
                Map = string.Empty,
                MapAlias = string.Empty
            };
        }).ToList();
    }
}
