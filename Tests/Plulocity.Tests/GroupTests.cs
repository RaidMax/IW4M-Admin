using System.Net;
using System.Reflection;
using Data.Models.Server;
using IW4MAdmin.Plugins.Login;
using IW4MAdmin.Plugins.Plulocity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Alerts;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Dtos;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using SharedLibraryCore.Services;
using WebCommon.Services;
using WebfrontCore.Components.Features.Servers.Models;
using WebfrontCore.Core.Services;
using Xunit;
using static Plulocity.Tests.PlulocityTests;

namespace Plulocity.Tests;

/// <summary>Networks whose real servers are monitored: shown as one, counted as they are, moved between freely.</summary>
public class GroupTests : IDisposable
{
    private const string Id = "network:127.0.0.1:1";
    private readonly NetworkService _networks = new(NullLogger<NetworkService>.Instance, new DefaultSettings());
    private readonly Proxy _proxy;
    private readonly IManager _manager = DispatchProxy.Create<IManager, FakeManager>();
    private readonly List<Server> _servers;
    private readonly NetworkConfiguration _settings;
    private readonly NetworkGroups _groups;
    private string _can = "\"move\",\"say\",\"id\",\"where\"";
    private string _where = """{"ok":true,"server":"bravo"}""";
    private string[]? _games;

    public GroupTests()
    {
        Utilities.CurrentLocalization = new SharedLibraryCore.Localization.Layout(new Dictionary<string, string>
        {
            ["WEBFRONT_PLULOCITY_SERVERS"] = "{{count}} servers",
            ["PLUGINS_PLULOCITY_WARN_TWICE"] = "{{network}} twice",
            ["PLUGINS_PLULOCITY_WARN_UNMONITORED"] = "{{network}} lacks {{servers}}"
        });
        Utilities.DefaultLogger ??= NullLogger.Instance;
        _proxy = new Proxy(Answer);
        _servers = [Monitored("alpha", 29861), Monitored("bravo", 29862)];
        ((FakeManager)(object)_manager).Servers = _servers;
        var view = Server(_proxy);
        ((FakeManager)(object)_manager).Parsers = [view.RconParser];
        var factory = DispatchProxy.Create<IRConConnectionFactory, Connections>();
        ((Connections)(object)factory).Connection = view.RemoteConnection;
        _settings = new NetworkConfiguration { Address = $"127.0.0.1:{_proxy.Address.Port}", Parser = view.RconParser.Name };
        _groups = new NetworkGroups(NullLogger<NetworkGroups>.Instance, new PlulocityConfiguration { Networks = [_settings] },
            factory, _networks, new ApplicationConfiguration()) { WarningDelay = TimeSpan.Zero };
    }

    public void Dispose() => _proxy.Dispose();

    private string[] Answer(string command)
    {
        if (command.StartsWith("plulocity where")) return [_where + "\n"];
        if (command != "plulocity") return ["{\"ok\":true}\n"];
        var games = _games ?? ["127.0.0.1:29861", "127.0.0.1:29862"];
        return
        [
            $$"""{"plulocity":1,"name":"Net","port":29850,"address":"203.0.113.5","servers":2,"can":[{{_can}}]}""" + "\n",
            $$"""{"server":"alpha","slots":18,"online":true,"open":true,"game":"{{games[0]}}","players":[0],"ids":["735575"]}""" + "\n",
            $$"""{"server":"bravo","slots":18,"online":true,"open":true,"game":"{{games[1]}}","players":[],"ids":[]}""" + "\n",
            """{"moves":[{"id":"735575","from":"alpha","to":"bravo","seconds":2,"rescued":false}]}""" + "\n"
        ];
    }

    private Server Monitored(string name, int port)
    {
        var server = Check.Server(new EFServer { ServerId = port, Port = port }, Data.Models.Reference.Game.T6);
        Set(server, "Manager", _manager);
        Set(server, "Maps", new List<Map>());
        Set(server, "ResolvedIpEndPoint", new IPEndPoint(IPAddress.Loopback, port));
        var parser = DispatchProxy.Create<IEventParser, Parser>();
        server.EventParser = parser;
        Set(server, "Hostname", name);
        SetField(server, "_stateChecker", DispatchProxy.Create<IServerStateChecker, NoError>());
        return server;
    }

    private static void Set(Server server, string property, object value) =>
        typeof(Server).GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(server, value);

    private static void SetField(Server server, string field, object value) => typeof(IW4MAdmin.IW4MServer)
        .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(server, value);

    private static EFClient Player(Server server, long id = 735575, int seconds = 600)
    {
        var client = new EFClient
        {
            ClientId = 7, NetworkId = id, ClientNumber = 0, CurrentServer = server, GameName = Data.Models.Reference.Game.T6,
            ConnectionTime = DateTime.UtcNow.AddSeconds(-seconds),
            CurrentAlias = new Data.Models.EFAlias { Name = "Ann", IPAddress = 16909060 }
        };
        return client;
    }

    private Task Update() => _groups.UpdateAsync(_manager, _settings, CancellationToken.None);
    private Task<ClientMove?> Detect(EFClient client) => _groups.DetectMoveAsync(client, CancellationToken.None);
    private Task Leave(EFClient client) => _groups.OnClientLeft(new ClientStateDisposeEvent { Client = client }, CancellationToken.None);
    private List<Alert.AlertState> Alerts => ((FakeManager)(object)_manager).Alerts.Added;

    // ---- which servers belong together ----

    [Fact]
    public async Task Servers_are_matched_by_the_address_the_proxy_tells()
    {
        await Update();
        var group = Assert.Single(_groups.GetGroups());
        Assert.Equal(("Net", "2 servers"), (group.Name, group.DisplayMap));
        Assert.Equal(_servers.Select(server => server.Id), group.ServerIds);
        Assert.All(_servers, server => Assert.Equal(("203.0.113.5", 29850), (server.JoinAddress!.Address, server.JoinPort)));
        Assert.Empty(Alerts);
    }

    [Fact]
    public async Task The_same_port_is_not_enough_but_the_settings_are()
    {
        _games = ["172.16.0.1:29861", "172.16.0.1:29862"];
        await Update();
        Assert.Empty(_groups.GetGroups());
        Assert.Contains("alpha, bravo", Assert.Single(Alerts).Message);

        _settings.Servers["bravo"] = _servers[1].Id;
        await Update();
        Assert.Equal([_servers[1].Id], Assert.Single(_groups.GetGroups()).ServerIds);
        Assert.False(_networks.Find(_groups.GetGroups().Single().Id)!.IsMonitored(
            _networks.Groups.Single().Network.FindServer("alpha")!));
    }

    [Theory]
    [InlineData("127.0.0.1:29861", "10.0.0.9", false)]
    [InlineData("127.0.0.1:29861", "127.0.0.1", true)]
    [InlineData("127.0.0.1:29862", "127.0.0.1", false)]
    [InlineData("", "127.0.0.1", false)]
    public void A_loopback_address_only_counts_from_this_machine(string game, string proxy, bool matches) =>
        Assert.Equal(matches, KnownNetwork.IsGameAddress(_servers[0], game, IPAddress.Parse(proxy)));

    [Fact]
    public async Task Owners_are_told_once_if_everyone_would_count_twice()
    {
        _servers.Add(Monitored("the view", _proxy.Address.Port));
        await Update();
        await Update();
        var alert = Assert.Single(Alerts);
        Assert.Equal(("Net twice", Data.Models.Client.EFClient.Permission.Owner), (alert.Message, alert.MinimumPermission));
    }

    [Fact]
    public async Task A_server_that_is_no_longer_monitored_leaves_the_group()
    {
        await Update();
        var gone = _servers[1];
        _servers.Remove(gone);
        await _networks.OnMonitoringStopped(new MonitorStopEvent { Server = gone, Source = gone }, CancellationToken.None);
        Assert.Null(gone.JoinAddress);
        await Update();
        Assert.Equal([_servers[0].Id], Assert.Single(_groups.GetGroups()).ServerIds);
    }

    [Fact]
    public async Task Players_are_moved_by_their_id()
    {
        await Update();
        _servers[0].Clients.Add(Player(_servers[0]));
        var known = _networks.FindFor(_servers[0])!;
        Assert.Equal("alpha", _networks.ServerOf(known.Id, 7)!.Name);
        Assert.True((await _networks.MoveAsync(known, _servers[0].Clients[0], known.Network.FindServer("bravo")!, CancellationToken.None)).Success);
        Assert.Equal("plulocity move id:735575 bravo", _proxy.Received.Last());
    }

    // ---- moves ----

    [Fact]
    public async Task A_player_the_network_moved_did_not_come_anew()
    {
        await Update();
        var before = Player(_servers[0]);
        _servers[0].Clients.Add(before);
        _where = """{"ok":true,"server":"bravo","from":"alpha","seconds":2}""";
        Assert.Equal(new ClientMove("alpha", before), await Detect(Player(_servers[1], seconds: 0)));

        _servers[0].Clients.Clear();
        await Leave(before);
        Assert.Equal(new ClientMove("alpha", before), await Detect(Player(_servers[1], seconds: 0)));
    }

    [Fact]
    public async Task A_player_who_reconnects_comes_anew()
    {
        await Update();
        await Leave(Player(_servers[0]));
        Assert.Null(await Detect(Player(_servers[1], seconds: 0))); // the network says nothing of a move
    }

    [Fact]
    public async Task Someone_who_was_already_there_at_the_start_is_not_taken_for_moved()
    {
        await Update();
        _where = """{"ok":true,"server":"bravo","from":"alpha","seconds":2}""";
        Assert.Null(await Detect(Player(_servers[1], seconds: 0)));
    }

    [Fact]
    public async Task A_proxy_that_cannot_say_leaves_it_to_what_was_seen()
    {
        _can = "\"move\"";
        await Update();
        Assert.Null(await Detect(Player(_servers[1], seconds: 0)));
        var before = Player(_servers[0]);
        await Leave(before);
        Assert.Equal(new ClientMove("alpha", before), await Detect(Player(_servers[1], seconds: 0)));
        Assert.Null(await Detect(Player(_servers[0], seconds: 0))); // back to the same server is a new visit
        Assert.DoesNotContain(_proxy.Received, command => command.Contains("where"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_join_goes_on_without_an_answer(bool fails)
    {
        var detector = DispatchProxy.Create<IClientMoveDetector, Detector>();
        ((Detector)(object)detector).Answer = async token =>
        {
            if (fails) throw new InvalidOperationException();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };
        SetField(_servers[0], "_serviceProvider", new ServiceCollection().AddSingleton(detector).BuildServiceProvider());
        var detect = typeof(IW4MAdmin.IW4MServer).GetMethod("DetectMove", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var move = (Task<ClientMove?>)detect.Invoke(_servers[0], [Player(_servers[0])])!;
        Assert.Null(await move.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Servers_outside_of_networks_know_no_moves()
    {
        await Update();
        Assert.Null(await Detect(Player(Monitored("other", 1234))));
    }

    [Fact]
    public async Task The_login_goes_along_with_a_move_whichever_server_is_heard_of_first()
    {
        var states = new LoginStates();
        var plugin = new IW4MAdmin.Plugins.Login.Plugin(new LoginConfiguration { RequirePrivilegedClientLogin = true }, states);
        typeof(IW4MAdmin.Plugins.Login.Plugin).GetField("_manager", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, _manager);
        var active = ((FakeManager)(object)_manager).Active;
        var before = Player(_servers[0]);
        before.SetAdditionalProperty(LoginStates.LoginKey, true);
        states.AuthorizedClients[7] = true;
        var after = Player(_servers[1], seconds: 0);
        after.Move = new ClientMove("alpha", before);

        active.AddRange([before, after]);
        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateInitializeEvent { Client = after }, default);
        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateDisposeEvent { Client = before }, default);
        Assert.True(states.AuthorizedClients[7]);

        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateDisposeEvent { Client = after }, default);
        active.Clear();
        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateInitializeEvent { Client = after }, default);
        Assert.True(states.AuthorizedClients[7]);

        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateDisposeEvent { Client = after }, default);
        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateInitializeEvent { Client = Player(_servers[1]) }, default);
        Assert.False(states.AuthorizedClients[7]);
    }

    // ---- play time ----

    /// <summary>The next server is joined, and the client read, before the one they left has saved their time.</summary>
    [Fact]
    public async Task Play_time_of_both_servers_counts_when_the_join_is_seen_first()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var contexts = new Factory(new DbContextOptionsBuilder().UseSqlite(connection).Options);
        await using (var context = contexts.CreateContext())
        {
            await context.Database.MigrateAsync();
            var link = new Data.Models.EFAliasLink();
            context.Clients.Add(new Data.Models.Client.EFClient
            {
                NetworkId = 735575, GameName = Data.Models.Reference.Game.T6, TotalConnectionTime = 1000, AliasLink = link,
                FirstConnection = DateTime.UtcNow, LastConnection = DateTime.UtcNow, Active = true,
                CurrentAlias = new Data.Models.EFAlias { Name = "Ann", SearchableName = "ann", Link = link, DateAdded = DateTime.UtcNow }
            });
            await context.SaveChangesAsync();
        }

        var clients = new ClientService(NullLogger<ClientService>.Instance, contexts, new ApplicationConfiguration(), null!);
        ((FakeManager)(object)_manager).Clients = clients;
        var onAlpha = await clients.GetUnique(735575, Data.Models.Reference.Game.T6);
        var onBravo = await clients.GetUnique(735575, Data.Models.Reference.Game.T6);

        foreach (var (client, server, seconds) in new[] { (onAlpha, _servers[0], 600), (onBravo, _servers[1], 300) })
        {
            client.CurrentServer = server;
            client.ConnectionTime = DateTime.UtcNow.AddSeconds(-seconds);
            client.State = EFClient.ClientState.Connected;
            await client.OnDisconnect();
        }

        await using var check = contexts.CreateContext(false);
        Assert.InRange((await check.Clients.SingleAsync(client => client.NetworkId == 735575)).TotalConnectionTime, 1900, 1903);
    }

    // ---- one card ----

    [Fact]
    public void Servers_of_a_group_are_one_card_where_the_first_was()
    {
        var group = new ServerGroup { Id = Id, Name = "Net", ServerIds = ["b", "d", "missing"], DisplayMap = "2 servers" };
        var cards = ServerGroupMerge.Cards([Info("a", 1), Info("b", 1, 7, 8), Info("c", 1), Info("d", 9, 8, 9)], [group], TimeSpan.FromMinutes(5));

        Assert.Equal(["a", Id, "c"], cards.Select(card => card.Id));
        var card = cards[1];
        Assert.Equal(("Net", "2 servers", 36, 3), (card.Name, card.DisplayMap, card.MaxClients, card.ClientCount));
        Assert.Equal([7, 8, 9], card.Players.Select(player => player.ClientId).Order());
        Assert.Equal([1, 1, 9, 9], card.ChatHistory.Select(chat => chat.Time.Minute));
    }

    [Fact]
    public void Player_counts_taken_at_different_moments_add_up()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        List<ClientCountSnapshot> Counts(int offset, params int?[] counts) => counts
            .Select((count, i) => count is { } value ? new ClientCountSnapshot { Time = start.AddMinutes(5 * i).AddSeconds(offset), ClientCount = value } : null)
            .OfType<ClientCountSnapshot>().ToList();

        var total = ServerGroupMerge.History([Counts(10, 1, 2, 3, 4), Counts(200, 10, null, 30, null, null)], TimeSpan.FromMinutes(5));

        Assert.Equal([11, 12, 33, 34], total.Select(item => item.ClientCount));
        Assert.Empty(ServerGroupMerge.History([[], []], TimeSpan.Zero));
    }

    [Fact]
    public void The_scoreboard_of_a_group_has_everyone_once()
    {
        ScoreboardInfo Board(params long[] ids) => new()
        {
            ServerId = "x", ServerName = "x", MapName = "x", OrderByKey = "Score", ShouldOrderDescending = true,
            ClientInfo = ids.Select(id => new ClientScoreboardInfo { ClientName = "n", ClientId = id }).ToList()
        };
        var board = ServerGroupMerge.Merge(new ServerGroup { Id = Id, Name = "Net", ServerIds = [] }, [Board(1, 2), Board(2, 3)]);
        Assert.Equal([1, 2, 3], board.ClientInfo.Select(client => client.ClientId));
        Assert.True(board.ShouldOrderDescending);
    }

    private static ServerInfo Info(string id, int minute, params int[] players) => new()
    {
        Id = id, Name = id, MaxClients = 18, ClientCount = players.Length, Online = true,
        Players = players.Select(player => new PlayerInfo { ClientId = player }).ToList(),
        ChatHistory = [new ChatInfo { Time = new DateTime(2026, 1, 1, 0, minute, 0) }, new ChatInfo { Time = new DateTime(2026, 1, 1, 0, minute, 1) }],
        ClientHistory = new ClientHistoryInfo { ClientCounts = [] }
    };

    // ---- stand-ins ----

    public class FakeManager : DispatchProxy
    {
        public List<Server> Servers { get; set; } = [];
        public List<IRConParser> Parsers { get; set; } = [];
        public List<EFClient> Active { get; } = [];
        public ClientService? Clients { get; set; }
        public AlertList Alerts { get; }
        private readonly IAlertManager _alerts = Create<IAlertManager, AlertList>();
        public FakeManager() => Alerts = (AlertList)(object)_alerts;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "GetServers" or "get_Servers" => Servers.ToList(),
            "get_AdditionalRConParsers" => Parsers,
            "get_AlertManager" => _alerts,
            "GetActiveClients" => Active.ToList(),
            "GetClientService" => Clients,
            _ => method.ReturnType == typeof(CancellationToken) ? CancellationToken.None : null
        };
    }

    public class AlertList : DispatchProxy
    {
        public List<Alert.AlertState> Added { get; } = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IAlertManager.AddAlert)) Added.Add((Alert.AlertState)args![0]!);
            return null;
        }
    }

    public class NoError : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(bool) ? false : null;
    }

    public class Detector : DispatchProxy
    {
        public Func<CancellationToken, Task<ClientMove?>> Answer { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Answer((CancellationToken)args![1]!);
    }

    public class Connections : DispatchProxy
    {
        public IRConConnection Connection { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Connection;
    }

    public class Parser : DispatchProxy
    {
        private readonly IW4MAdmin.Application.EventParsers.BaseEventParser _parser = new(
            new IW4MAdmin.Application.Factories.ParserRegexFactory(new ServiceCollection()
                .AddTransient<IParserPatternMatcher, IW4MAdmin.Application.EventParsers.ParserPatternMatcher>().BuildServiceProvider()),
            NullLogger.Instance, new ApplicationConfiguration(), null!);

        public Parser() => _parser.Configuration.GuidNumberStyle = System.Globalization.NumberStyles.Integer;

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == "get_Configuration" ? _parser.Configuration : null;
    }
}
