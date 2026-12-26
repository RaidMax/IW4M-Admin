using SharedLibraryCore.Dtos;
using SharedLibraryCore.Helpers;
using WebCommon.Services;
using WebfrontCore.Components.Features.Servers.Models;

namespace WebfrontCore.Core.Services;

/// <summary>
/// Makes one server of those in a <see cref="ServerGroup"/>, to show them on one card
/// </summary>
public static class ServerGroupMerge
{
    private const int ChatMessages = 32;

    /// <summary>Puts each group where the first of its servers was, and takes its servers out</summary>
    public static List<ServerInfo> Cards(IReadOnlyList<ServerInfo> servers, IEnumerable<ServerGroup> groups,
        TimeSpan historyInterval)
    {
        var cards = servers.ToList();

        foreach (var group in groups)
        {
            var members = cards.Where(server => group.ServerIds.Contains(server.Id)).ToList();
            if (members.Count == 0)
            {
                continue;
            }

            cards[cards.IndexOf(members[0])] = Merge(group, members, historyInterval);
            cards.RemoveAll(members.Contains);
        }

        return cards;
    }

    public static ServerInfo Merge(ServerGroup group, IReadOnlyList<ServerInfo> members, TimeSpan historyInterval)
    {
        var first = members[0];
        var players = members.SelectMany(server => server.Players ?? []).ToList();
        // who changes servers can be on both for a moment
        var once = players.OrderByDescending(player => player.LastConnection).DistinctBy(player => player.ClientId).ToList();

        return new ServerInfo
        {
            Id = group.Id,
            Name = group.Name,
            Game = first.Game,
            Map = first.Map,
            DisplayMap = group.DisplayMap ?? string.Empty,
            ClientCount = Math.Max(0, members.Sum(server => server.ClientCount) - (players.Count - once.Count)),
            MaxClients = members.Sum(server => server.MaxClients),
            PrivateClientSlots = members.Sum(server => server.PrivateClientSlots),
            Players = once,
            ChatHistory = members.SelectMany(server => server.ChatHistory ?? []).OrderBy(chat => chat.Time)
                .TakeLast(ChatMessages).ToList(),
            ClientHistory = new ClientHistoryInfo
            {
                ClientCounts = History(members.Select(server => server.ClientHistory?.ClientCounts ?? []).ToList(),
                    historyInterval)
            },
            Online = members.Any(server => server.Online),
            IPAddress = first.IPAddress,
            Port = first.Port,
            ExternalIPAddress = first.ExternalIPAddress,
            ExternalPort = first.ExternalPort,
            ResolvedExternalIPAddress = first.ResolvedExternalIPAddress,
            ConnectProtocolUrl = first.ConnectProtocolUrl,
            IsPasswordProtected = first.IsPasswordProtected
        };
    }

    public static ScoreboardInfo Merge(ServerGroup group, IReadOnlyList<ScoreboardInfo> members) => new()
    {
        ServerId = group.Id,
        ServerName = group.Name,
        GameCode = members[0].GameCode,
        MapName = group.DisplayMap ?? string.Empty,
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
