using System.Net;
using System.Reflection;
using Data.Models.Server;
using IW4MAdmin.Plugins.Login;
using IW4MAdmin.Application.Misc;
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
using WebfrontCore.Components.Features.Servers.Models;
using WebfrontCore.Core.Services;
using Xunit;
using static Plulocity.Tests.PlulocityTests;

namespace Plulocity.Tests;

/// <summary>Networks whose real servers are monitored: shown as one, counted as they are, moved between freely.</summary>
[Collection("Shares the global translations and events")]
public class GroupTests : IDisposable
{
    private const string Id = "network:127.0.0.1:1";
    private readonly NetworkService _networks = new(NullLogger<NetworkService>.Instance, new DefaultSettings());
    private readonly Proxy _proxy;
    private readonly IManager _manager = DispatchProxy.Create<IManager, FakeManager>();
    private readonly List<Server> _servers;
    private readonly NetworkConfiguration _settings;
    private readonly PlulocityConfiguration _configuration;
    private readonly ApplicationConfiguration _appConfig = new() { Servers = [] };
    private readonly NetworkGroups _groups;
    private string _can = "\"move\",\"say\",\"id\",\"where\"";
    private string _where = """{"ok":true,"server":"bravo"}""";
    private string[]? _games;
    private string _seenAs = "";
    private bool _online = true, _broken;
    private int _listed = 2;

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
        _configuration = new PlulocityConfiguration { Networks = [_settings] };
        _groups = new NetworkGroups(NullLogger<NetworkGroups>.Instance, _configuration, factory,
            _networks, _appConfig, _managed = new ManagedServers(NullLogger<ManagedServers>.Instance, _appConfig, _clock), TimeProvider.System) { WarningDelay = TimeSpan.Zero };
    }

    private readonly ManagedServers _managed;
    private readonly Clock _clock = new();

    private class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => _proxy.Dispose();

    private string[] Answer(string command)
    {
        if (command.StartsWith("plulocity where")) return [_where + "\n"];
        if (command != "plulocity") return ["{\"ok\":true}\n"];
        if (_broken) return ["{\"plulocity\":1,\"servers\":9}\n"];
        var games = _games ?? ["127.0.0.1:29861", "127.0.0.1:29862"];
        var online = _online ? "true" : "false";
        string[] lines =
        [
            $$"""{"plulocity":1,"name":"Net","game":"t6mp","port":29850,"address":"203.0.113.5","servers":{{_listed}},"can":[{{_can}}]}""" + "\n",
            $$"""{"server":"alpha","slots":18,"online":true,"open":true,"game":"{{games[0]}}"{{_seenAs}},"players":[0],"ids":["735575"]}""" + "\n",
            $$"""{"server":"bravo","slots":18,"online":{{online}},"open":true,"game":"{{games[1]}}","players":[],"ids":[]}""" + "\n",
            """{"moves":[{"id":"735575","from":"alpha","to":"bravo","seconds":2,"rescued":false}]}""" + "\n"
        ];
        return _listed == 1 ? [lines[0], lines[1]] : lines;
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
        Set(server, "MaxClients", 18);
        Set(server, "ChatHistory", new List<ChatInfo>());
        SetField(server, "_stateChecker", DispatchProxy.Create<IServerStateChecker, NoError>());
        SetProxiedPlayers(server, new ServerNetworks([], NullLogger<ServerNetworks>.Instance));
        return server;
    }

    private static void Set(Server server, string property, object value) =>
        typeof(Server).GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(server, value);

    /// <summary>What a server gets when it is set up, which those here are not</summary>
    internal static void SetProxiedPlayers(Server server, IServerNetworks networks) => ProxiedPlayers.SetValue(server,
        Activator.CreateInstance(ProxiedPlayers.PropertyType, server, networks, TimeProvider.System, NullLogger.Instance));

    private static readonly PropertyInfo ProxiedPlayers = typeof(IW4MAdmin.IW4MServer).GetProperty("ProxiedPlayers", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static T OnProxiedPlayers<T>(Server server, string method, params object[] args) =>
        (T)ProxiedPlayers.PropertyType.GetMethod(method)!.Invoke(ProxiedPlayers.GetValue(server), args)!;

    private static IEnumerable<EFClient> FilterStatus(Server server, EFClient listed, List<EFClient> here) =>
        OnProxiedPlayers<IEnumerable<EFClient>>(server, "FilterStatus", new[] { listed }, here);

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
    private async Task<(string, EFClient?)?> Detect(EFClient client) =>
        await _groups.DetectMoveAsync(client, CancellationToken.None) is { } move ? (move.From.Name, move.PreviousClient) : null;
    private Task Leave(EFClient client) => _groups.OnClientLeft(new ClientStateDisposeEvent { Client = client }, CancellationToken.None);
    private List<Alert.AlertState> Alerts => ((FakeManager)(object)_manager).Alerts.Added;

    [Fact]
    public async Task A_message_to_a_monitored_server_is_sent_as_one_to_all_of_them_is()
    {
        await Update();
        _proxy.Received.Clear();
        _servers[0].RconParser = _servers[1].RconParser = ((FakeManager)(object)_manager).Parsers[0];
        typeof(Server).GetField("ServerLogger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_servers[1], NullLogger.Instance);
        var bravo = Assert.Single(_groups.GetNetworks()).Servers[1];
        Assert.True((await _groups.SayAsync(bravo, "hello", CancellationToken.None)).Success);
        var sent = Assert.Single(((FakeManager)(object)_manager).GameEvents);
        Assert.Equal((GameEvent.EventType.Broadcast, _servers[1]), (sent.Type, sent.Owner));
        Assert.Empty(_proxy.Received);

        _online = false; // the proxy says why it does not work
        await Update();
        await _groups.SayAsync(bravo, "hello", CancellationToken.None);
        Assert.StartsWith("plulocity say bravo ", _proxy.Received.Last());
    }

    // ---- which servers belong together ----

    [Fact]
    public async Task Servers_are_matched_by_the_address_the_proxy_tells()
    {
        await Update();
        var group = Assert.Single(_groups.GetNetworks());
        Assert.Equal(("Net", "2 servers"), (group.Name, group.DisplayMap));
        Assert.Equal(_servers, group.Servers.Select(server => server.Monitored));
        Assert.Null(group.Monitored);
        Assert.All(_servers, server => Assert.Equal(("203.0.113.5", 29850), (server.JoinAddress!.Address, server.JoinPort)));
        Assert.Empty(Alerts);
    }

    [Fact]
    public async Task The_same_port_is_not_enough_but_the_settings_are()
    {
        _games = ["172.16.0.1:29861", "172.16.0.1:29862"];
        await Update();
        Assert.Empty(_groups.GetNetworks());
        Assert.Contains("alpha, bravo", Assert.Single(Alerts).Message);

        _settings.Servers["bravo"] = new NetworkServerConfiguration { Address = _servers[1].Id };
        await Update();
        Assert.Equal([_servers[1].Id], ServerNetworkMerge.MonitoredIds(Assert.Single(_groups.GetNetworks())));
        Assert.False(_networks.Find(_groups.GetNetworks().Single().Id)!.IsMonitored(
            _networks.All.Single().Network.FindServer("alpha")!));
    }

    [Theory]
    [InlineData("127.0.0.1:29861", "10.0.0.9", false)]
    [InlineData("127.0.0.1:29861", "127.0.0.1", true)]
    [InlineData("127.0.0.1:29862", "127.0.0.1", false)]
    [InlineData("127.0.0.1:0", "127.0.0.1", false)]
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
        Assert.Null(gone.ProxyAddress);
        Assert.Equal([_servers[0].Id], ServerNetworkMerge.MonitoredIds(Assert.Single(_groups.GetNetworks())));
        await Update();
        Assert.Equal([_servers[0].Id], ServerNetworkMerge.MonitoredIds(Assert.Single(_groups.GetNetworks())));
    }

    [Fact]
    public async Task Servers_and_networks_can_come_and_go_while_running()
    {
        Task UpdateAll() => _groups.UpdateAllAsync(_manager, CancellationToken.None);
        List<string> Grouped() => _groups.GetNetworks().SelectMany(ServerNetworkMerge.MonitoredIds).ToList();
        var bravo = _servers[1];
        _servers.Clear();
        await UpdateAll();
        Assert.Empty(_proxy.Received); // too early to ask

        _servers.Add(Monitored("alpha", 29861));
        await UpdateAll();
        Assert.Equal(["127.0.0.1:29861"], Grouped());
        _servers.Add(bravo);
        await UpdateAll();
        Assert.Equal(["127.0.0.1:29861", "127.0.0.1:29862"], Grouped());

        // the file was read again: another address for bravo, then no such network
        _servers.Add(Monitored("new bravo", 5));
        _configuration.Networks = [new NetworkConfiguration { Address = _settings.Address, Parser = _settings.Parser, Servers = new() { ["bravo"] = new NetworkServerConfiguration { Address = "127.0.0.1:5" } } }];
        await UpdateAll();
        Assert.Equal(["127.0.0.1:29861", "127.0.0.1:5"], Grouped());
        Assert.Null(bravo.JoinAddress);
        _configuration.Networks = null!;
        await UpdateAll();
        Assert.Empty(_groups.GetNetworks());
        Assert.All(_servers, server => Assert.Null(server.JoinAddress));
    }

    [Fact]
    public async Task A_new_server_gets_time_before_anyone_is_warned()
    {
        _servers.RemoveAt(1);
        _groups.WarningDelay = TimeSpan.FromSeconds(1);
        await Update();
        Assert.Empty(Alerts);
        await Task.Delay(1100);
        await Update();
        Assert.Equal("Net lacks bravo", Assert.Single(Alerts).Message);
    }

    /// <summary>With the real reader of settings, from the first start on, when it makes the file.</summary>
    [Fact]
    public async Task Edits_of_the_settings_file_arrive()
    {
        Directory.CreateDirectory(Path.Combine(Utilities.OperatingDirectory, "Configuration"));
        var path = Path.Combine(Utilities.PluginsDirectory, "Plulocity", "PlulocityPluginSettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Delete(path);
        using var watcher = new IW4MAdmin.Application.IO.ConfigurationWatcher();
        using var handler = new IW4MAdmin.Application.IO.BaseConfigurationHandlerV2<PlulocityConfiguration>(
            NullLogger<IW4MAdmin.Application.IO.BaseConfigurationHandlerV2<PlulocityConfiguration>>.Instance, watcher);
        try
        {
            var configuration = await handler.Get("PlulocityPluginSettings", new PlulocityConfiguration());
            watcher.Enable();
            await File.WriteAllTextAsync(path, """{"Networks":[{"Address":"10.0.0.1:1","Servers":{"hub":"hub:28960"}}]}""");
            for (var i = 0; i < 50 && configuration.Networks.Length == 0; i++) await Task.Delay(100);
            Assert.Equal("hub:28960", Assert.Single(configuration.Networks).Servers["hub"].Address);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Plugins connect on load, before the encodings are registered.</summary>
    [Fact]
    public void A_connection_can_be_made_before_anything_else_is_set_up()
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(new ApplicationConfiguration()).BuildServiceProvider();
        var type = typeof(IW4MAdmin.Application.Factories.ParserRegexFactory).Assembly.GetType("IW4MAdmin.Application.Factories.RConConnectionFactory", true)!;
        var factory = (IRConConnectionFactory)Activator.CreateInstance(type, services)!;
        Assert.NotNull(factory.CreateConnection(new IPEndPoint(IPAddress.Loopback, 1), "", "COD"));
        Assert.Equal("windows-1252", Utilities.EncodingType.WebName);
    }

    /// <summary>The game lists everyone who has just come with the address of the proxy.</summary>
    [Theory]
    [InlineData("127.0.0.1", null, null, false)]
    [InlineData("127.0.0.1", 5, null, false)]
    [InlineData("127.0.0.1", 60, null, true)] // it stays like that behind some networks, and they have to get in
    [InlineData("1.2.3.4", null, "1.2.3.4", false)]
    [InlineData("1.2.3.4", 60, "1.2.3.4", false)]
    public async Task The_address_of_the_proxy_is_nobodys_own(string listed, int? secondsHere, string? address, bool isUnknown)
    {
        await Update();
        List<EFClient> here = secondsHere is { } seconds ? [Player(_servers[0], seconds: seconds)] : [];
        var client = Player(_servers[0]);
        client.IPAddress = listed.ConvertToIP();

        Assert.Same(client, Assert.Single(FilterStatus(_servers[0], client, here)));
        Assert.Equal((address?.ConvertToIP(), isUnknown), (client.IPAddress, client.IsAddressUnknown));

        client.IPAddress = listed.ConvertToIP();
        FilterStatus(Monitored("ordinary", 7), client, here);
        Assert.Equal(listed.ConvertToIP(), client.IPAddress);
    }

    /// <summary>The proxy can be on another network with its servers than with IW4MAdmin.</summary>
    [Theory]
    [InlineData(",\"proxy\":\"10.0.0.9\"", "10.0.0.9")]
    [InlineData(",\"proxy\":\"nonsense\"", "127.0.0.1")]
    [InlineData("", "127.0.0.1")]
    public async Task The_address_of_the_proxy_is_the_one_each_server_sees(string seenAs, string expected)
    {
        _seenAs = seenAs;
        await Update();
        Assert.Equal([expected, "127.0.0.1"], _servers.Select(server => server.ProxyAddress.ToString()));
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

    // ---- servers that are monitored because of the network alone ----

    private FakeManager Fakes => (FakeManager)(object)_manager;
    private Task UpdateAll() => _groups.UpdateAllAsync(_manager, CancellationToken.None);
    private async Task<List<ServerConfiguration>> Start() =>
        (await Task.WhenAll(_groups.GetServersAsync(_manager, CancellationToken.None))).SelectMany(servers => servers).ToList();

    private async Task<List<ServerConfiguration>> Added(int count)
    {
        for (var i = 0; i < 40 && Fakes.Added.Count < count; i++) await Task.Delay(50);
        return Fakes.Added.ToList();
    }

    [Fact]
    public async Task A_network_with_the_password_of_its_servers_needs_nothing_else()
    {
        Assert.False(_groups.HasServers);
        _settings.ServerPassword = "rcon";
        _settings.Parser = ""; // found by the game
        _settings.Password = "p@ss:w/rd";
        Fakes.Parsers.Add(Named("Plutonium T6 Parser (2024)"));
        _can += ",\"log\"";
        _settings.Servers["bravo"] = new NetworkServerConfiguration
            { Address = "bravo:29862", Password = "other", PerformanceBucketCode = "zm", Rules = ["be nice"], ManualLogPath = "/logs/bravo.log" };
        Assert.True(_groups.HasServers);

        var servers = await Start();

        Assert.Equal(["127.0.0.1:29861", "bravo:29862"], servers.Select(server => $"{server.IPAddress}:{server.Port}"));
        Assert.Equal(["rcon", "other"], servers.Select(server => server.Password));
        Assert.All(servers, server => Assert.Equal("Plutonium T6 Parser (2024)", server.RConParserVersion));
        Assert.Equal(("zm", "be nice", "/logs/bravo.log", null), (servers[1].PerformanceBucketCode, servers[1].Rules[0], servers[1].ManualLogPath, servers[1].GameLogServerUrl));
        Assert.Equal("/alpha", new Uri(servers[0].ManualLogPath).LocalPath);
        Assert.Equal((":p@ss:w/rd", _proxy.Address.Port), (Uri.UnescapeDataString(servers[0].GameLogServerUrl.UserInfo), servers[0].GameLogServerUrl.Port));

        // they are on their way, so they are neither added again nor missed
        _servers.Clear();
        await UpdateAll();
        await UpdateAll();
        Assert.Empty(Fakes.Added);
        Assert.Empty(Alerts);
    }

    [Fact]
    public async Task Servers_in_the_settings_are_left_to_them()
    {
        _settings.ServerPassword = "rcon";
        _servers.RemoveAt(1);
        _appConfig.Servers = [new ServerConfiguration { IPAddress = "localhost", Port = 29862 }]; // down, and by another name
        Assert.Equal(["127.0.0.1:29861"], (await Start()).Select(server => $"{server.IPAddress}:{server.Port}"));
        await UpdateAll();
        Assert.Empty(Fakes.Added);
    }

    [Fact]
    public async Task Servers_come_and_go_with_the_network()
    {
        _settings.ServerPassword = "rcon";
        _servers.RemoveAt(1);
        await UpdateAll();
        Assert.Equal(29862, Assert.Single(await Added(1)).Port); // alpha is there already

        _online = false; // only down, and then no answer at all
        await UpdateAll();
        await UpdateAll();
        _broken = true;
        await UpdateAll();
        await UpdateAll();
        Assert.Empty(Fakes.Removed);
        _broken = false;

        _listed = 1;
        await UpdateAll();
        Assert.Empty(Fakes.Removed);
        await UpdateAll();
        Assert.Equal("127.0.0.1:29862", Assert.Single(Fakes.Removed));

        _listed = 2;
        await UpdateAll();
        await Task.Delay(200);
        Assert.Single(Fakes.Added); // it is down, so it can wait
        _online = true;
        await UpdateAll();
        Assert.Equal(2, (await Added(2)).Count);
        _configuration.Networks = [];
        await UpdateAll();
        Assert.Equal(2, Fakes.Removed.Count);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_tried_again_but_less_and_less_often()
    {
        _settings.ServerPassword = "rcon";
        _servers.RemoveAt(1);
        Fakes.Fails = true;

        async Task<int> AttemptsAfter(double minutes)
        {
            _clock.Now += TimeSpan.FromMinutes(minutes);
            await UpdateAll();
            await Task.Delay(150);
            return Fakes.Added.Count;
        }

        Assert.Equal(1, await AttemptsAfter(0));
        Assert.Equal(1, await AttemptsAfter(0.9));
        Assert.Equal(2, await AttemptsAfter(0.2));
        Assert.Equal(2, await AttemptsAfter(1.5));
        Assert.Equal(3, await AttemptsAfter(1));
        Assert.Equal(3, await AttemptsAfter(3.5));
        _online = false; // the proxy says that it is down, so there is no point
        Assert.Equal(3, await AttemptsAfter(1));
        _online = true;
        Assert.Equal(4, await AttemptsAfter(0));
        Assert.Empty(Fakes.Removed);
    }

    /// <summary>With a path for the log, as those from the proxy have, IW4MAdmin leaves that to whoever set the path.</summary>
    [Fact]
    public async Task Servers_of_a_network_write_their_log_and_hide_the_address_they_are_monitored_at()
    {
        using var game = new Proxy(command => command switch
        {
            "g_logsync" => ["\"g_logsync\" is: \"0^7\" default: \"0^7\"\n"],
            "g_log" => ["\"g_log\" is: \"^7\" default: \"^7\"\n"],
            _ => [] // nobody waits for an answer when something is set
        });
        var server = Server(game);
        typeof(Server).GetField("<ServerConfig>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(server,
            new ServerConfiguration { IPAddress = "127.0.0.1", Port = game.Address.Port, ManualLogPath = "file:///bravo" });
        var started = new MonitorStartEvent { Server = server, Source = server };

        await _managed.OnMonitoringStarted(started, CancellationToken.None);
        Assert.Empty(game.Received); // any other server is left alone
        Assert.Null(server.JoinAddress);

        _games = ["127.0.0.1:29861", server.Id];
        _settings.ServerPassword = "rcon";
        _servers.RemoveAt(1);
        await UpdateAll();
        await _managed.OnMonitoringStarted(started, CancellationToken.None);
        Assert.Null(server.JoinPort); // which keeps it off the master list
        Assert.Contains("set g_logsync 2", game.Received);
        Assert.Contains("set g_log \"games_mp.log\"", game.Received);
        Assert.Contains("set logfile 2", game.Received);
    }

    [Fact]
    public async Task Changed_settings_reach_the_servers()
    {
        _settings.ServerPassword = "rcon";
        _servers.RemoveAt(1);
        await UpdateAll();
        var bravo = Assert.Single(await Added(1));

        _settings.Servers["bravo"] = new NetworkServerConfiguration { Rules = ["new"], CustomHostname = "Bravo" };
        await UpdateAll();
        Assert.Equal(("new", "Bravo"), (bravo.Rules[0], bravo.CustomHostname));
        Assert.Empty(Fakes.Removed);

        _settings.ServerPassword = "changed";
        await UpdateAll();
        Assert.Single(Fakes.Removed);
        await UpdateAll();
        Assert.Equal("changed", (await Added(2))[1].Password);

        // the owner takes it over
        _appConfig.Servers = [new ServerConfiguration { IPAddress = "127.0.0.1", Port = 29862 }];
        var monitored = Monitored("bravo", 29862);
        Fakes.Servers = [monitored];
        _configuration.Networks = [];
        await UpdateAll();
        Assert.Single(Fakes.Removed);
    }

    [Fact]
    public async Task A_network_that_does_not_answer_at_the_start_is_an_error()
    {
        _settings.ServerPassword = "rcon";
        _broken = true;
        await Assert.ThrowsAsync<SharedLibraryCore.Exceptions.ServerException>(Start);
    }

    [Fact]
    public void Details_of_a_server_can_be_just_an_address()
    {
        const string json = """{"Servers":{"a":"a:1","b":{"Address":"b:2","Password":"x"}}}""";
        var settings = System.Text.Json.JsonSerializer.Deserialize<NetworkConfiguration>(json)!;
        Assert.Equal(("a:1", "b:2", "x"), (settings.Servers["a"].Address, settings.Servers["b"].Address, settings.Servers["b"].Password));
        Assert.Contains(json[1..^1], System.Text.Json.JsonSerializer.Serialize(settings));
        Assert.True(settings.AddsServers);
    }

    [Fact]
    public async Task A_network_of_one_server_is_shown_as_that_server()
    {
        _listed = 1;
        await Update();
        var cards = ServerNetworkMerge.Cards([Info(_servers[0].Id, 1)], _groups.GetNetworks(), TimeSpan.FromMinutes(5));
        Assert.Equal(_servers[0].Id, Assert.Single(cards).Id);
    }

    private static IRConParser Named(string name) =>
        new IW4MAdmin.Application.RConParsers.BaseRConParser(NullLogger<IW4MAdmin.Application.RConParsers.BaseRConParser>.Instance, Regexes()) { Name = name };

    internal static IW4MAdmin.Application.Factories.ParserRegexFactory Regexes() => new(new ServiceCollection()
        .AddTransient<IParserPatternMatcher, IW4MAdmin.Application.EventParsers.ParserPatternMatcher>().BuildServiceProvider());

    // ---- moves ----

    [Fact]
    public async Task A_player_the_network_moved_did_not_come_anew()
    {
        await Update();
        var before = Player(_servers[0]);
        _servers[0].Clients.Add(before);
        _where = """{"ok":true,"server":"bravo","from":"alpha","seconds":2}""";
        Assert.Equal(("alpha", before), await Detect(Player(_servers[1], seconds: 0)));

        _servers[0].Clients.Clear();
        await Leave(before);
        Assert.Equal(("alpha", before), await Detect(Player(_servers[1], seconds: 0)));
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
        Assert.Equal(("alpha", before), await Detect(Player(_servers[1], seconds: 0)));
        Assert.Null(await Detect(Player(_servers[0], seconds: 0))); // back to the same server is a new visit
        Assert.DoesNotContain(_proxy.Received, command => command.Contains("where"));
    }

    [Fact]
    public async Task A_server_that_went_away_is_a_rescue()
    {
        await Update();
        await Leave(Player(_servers[0]));
        _where = """{"ok":true,"server":"bravo","from":"alpha","seconds":2,"rescued":true}""";
        Assert.True((await _groups.DetectMoveAsync(Player(_servers[1], seconds: 0), default))!.IsRescue);
    }

    [Fact]
    public async Task Coming_from_a_server_that_is_not_monitored_is_a_join()
    {
        _servers.RemoveAt(0);
        await Update();
        await Leave(Player(_servers[0]));
        _where = """{"ok":true,"server":"bravo","from":"alpha","seconds":2}""";
        Assert.Null(await Detect(Player(_servers[0], seconds: 0)));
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
        await Update();
        var network = _groups.GetNetworks().Single();
        after.MoveInfo = new ClientMove { Network = network, From = network.Servers[0], To = network.Servers[1], PreviousClient = before };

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

    /// <summary>
    /// A server that crashed never says that its players left. The whole way, from the join in the log of the next one.
    /// </summary>
    [Fact]
    public async Task Someone_who_was_moved_never_counts_on_both_servers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (contexts, clients) = await Database(connection);
        await Update();
        foreach (var server in _servers)
        {
            SetProxiedPlayers(server, new ServerNetworks([_groups], NullLogger<ServerNetworks>.Instance));
            for (var i = 0; i < 18; i++) server.Clients.Add(null!);
        }

        var before = await clients.GetUnique(735575, Data.Models.Reference.Game.T6);
        before.CurrentServer = _servers[0];
        before.CurrentAlias = new Data.Models.EFAlias { Name = "Ann", IPAddress = 16909060 };
        before.ClientNumber = 3;
        before.State = EFClient.ClientState.Connected;
        before.ConnectionTime = DateTime.UtcNow.AddSeconds(-600);
        _servers[0].Clients[3] = before;
        _where = """{"ok":true,"server":"bravo","from":"alpha","seconds":2,"rescued":true}""";
        var events = ((FakeManager)(object)_manager).GameEvents;

        await Process(_servers[1], new GameEvent { Type = GameEvent.EventType.PreConnect, Owner = _servers[1], Origin = Listed(5) });

        Assert.Same(before, _servers[1].Clients[5].MoveInfo.PreviousClient);
        var leave = Assert.Single(events, e => e.Type == GameEvent.EventType.PreDisconnect);
        Assert.Equal((_servers[0], before), (leave.Owner, leave.Origin));
        await Process(_servers[0], leave);
        Assert.Empty(_servers[0].GetClientsAsList());
        Assert.Single(_servers[1].GetClientsAsList());
        await using (var check = contexts.CreateContext(false))
            Assert.InRange((await check.Clients.SingleAsync(client => client.NetworkId == 735575)).TotalConnectionTime, 1600, 1610);

        // a status from before does not bring them back, but the log does, and then they are off the other one
        Assert.True(HasMovedAway(_servers[0]));
        Assert.False(HasMovedAway(_servers[1]));
        _where = """{"ok":true,"server":"alpha","from":"bravo","seconds":1}""";
        events.Clear();
        await Process(_servers[0], new GameEvent { Type = GameEvent.EventType.PreConnect, Owner = _servers[0], Origin = Listed(3) });
        await Process(_servers[1], Assert.Single(events, e => e.Type == GameEvent.EventType.PreDisconnect));
        Assert.False(HasMovedAway(_servers[0]));
        Assert.True(HasMovedAway(_servers[1]));
        Assert.Equal([1, 0], _servers.Select(server => server.GetClientsAsList().Count));
    }

    private static EFClient Listed(int slot) => new()
    {
        NetworkId = 735575, ClientNumber = slot, CurrentAlias = new Data.Models.EFAlias { Name = "Ann" },
        State = EFClient.ClientState.Connecting
    };

    private static bool HasMovedAway(Server server) => !FilterStatus(server, Listed(0), []).Any();

    private static async Task Process(Server server, GameEvent gameEvent) => await (Task<bool>)typeof(IW4MAdmin.IW4MServer)
        .GetMethod("ProcessEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(server, [gameEvent])!;

    // ---- play time ----

    /// <summary>The next server is joined, and the client read, before the one they left has saved their time.</summary>
    [Fact]
    public async Task Play_time_of_both_servers_counts_when_the_join_is_seen_first()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (contexts, clients) = await Database(connection);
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

    [Fact]
    public async Task Everyone_hears_of_a_move_once_and_not_of_an_ordinary_join()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (contexts, clients) = await Database(connection);
        ((FakeManager)(object)_manager).Penalties = new PenaltyService(contexts, new ApplicationConfiguration());
        await Update();
        var client = await clients.GetUnique(735575, Data.Models.Reference.Game.T6);
        client.CurrentServer = _servers[1];
        client.CurrentAlias = new Data.Models.EFAlias { Name = "Ann" };
        var events = ((FakeManager)(object)_manager).Events;

        await client.OnJoin(16909060, false);
        Assert.Single(events.OfType<ClientStateAuthorizeEvent>());
        Assert.Empty(events.OfType<ClientMoveEvent>());

        events.Clear();
        var network = _groups.GetNetworks().Single();
        client.MoveInfo = new ClientMove { Network = network, From = network.Servers[0], To = network.Servers[1] };
        await client.OnJoin(null, false); // no address yet, so they are not in
        Assert.Empty(events.OfType<ClientMoveEvent>());
        await client.OnJoin(16909060, false);
        await client.OnJoin(16909060, false);

        var move = Assert.Single(events.OfType<ClientMoveEvent>());
        Assert.Equal((client, client.MoveInfo, _servers[1]), (move.Client, move.Move, move.Source));
        Assert.IsType<ClientStateAuthorizeEvent>(events[events.IndexOf(move) - 1]);
    }

    /// <summary>As when the game lists everyone with the address of the proxy for good.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_an_address_of_their_own_players_get_in_once_and_a_ban_hits_only_one(bool link)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (contexts, clients) = await Database(connection, link);
        var penalties = new PenaltyService(contexts, new ApplicationConfiguration { EnableImplicitAccountLinking = link });
        ((FakeManager)(object)_manager).Penalties = penalties;
        await using (var context = contexts.CreateContext())
        {
            var other = new Data.Models.EFAliasLink();
            context.Clients.Add(new Data.Models.Client.EFClient
            {
                NetworkId = 1004, GameName = Data.Models.Reference.Game.T6, AliasLink = other, Active = true,
                FirstConnection = DateTime.UtcNow, LastConnection = DateTime.UtcNow,
                CurrentAlias = new Data.Models.EFAlias { Name = "Bob", SearchableName = "bob", Link = other, DateAdded = DateTime.UtcNow }
            });
            await context.SaveChangesAsync();
        }

        await Update();
        var events = ((FakeManager)(object)_manager).Events;
        var ann = await Here(735575, 0);
        var bob = await Here(1004, 1);
        bob.Name = "Robert";

        await Status(ann);
        Assert.Empty(events); // the game may still be told
        ann.ConnectionTime = bob.ConnectionTime = DateTime.UtcNow.AddMinutes(-1);
        foreach (var client in new[] { ann, bob, ann, bob }) await Status(client);
        Assert.Equal([ann, bob], events.OfType<ClientStateAuthorizeEvent>().Select(item => item.Client));
        Assert.Equal((null, null), (ann.IPAddress, bob.IPAddress));
        Assert.NotEqual(ann.AliasLinkId, bob.AliasLinkId);

        await using (var context = contexts.CreateContext())
        {
            var aliases = await context.Aliases.ToListAsync();
            Assert.All(aliases, alias => Assert.Null(alias.IPAddress));
            Assert.Equal(["Ann", "Bob", "Robert"], aliases.Select(alias => alias.Name).Order());
            Assert.Equal(bob.AliasLinkId, aliases.Single(alias => alias.Name == "Robert").LinkId);
            context.Clients.Add(new Data.Models.Client.EFClient { ClientId = 99, NetworkId = 99, AliasLinkId = bob.AliasLinkId, CurrentAliasId = bob.CurrentAliasId });
            await context.SaveChangesAsync();
        }

        await penalties.Create(new Data.Models.EFPenalty
        {
            Type = Data.Models.EFPenalty.PenaltyType.Ban, Offender = ann, Punisher = new EFClient { ClientId = 99, AdministeredPenalties = [] },
            Link = new Data.Models.EFAliasLink { AliasLinkId = ann.AliasLinkId }, Offense = "test"
        });
        Assert.True(await bob.CanConnect(null, link));
        Assert.True(await bob.CanConnect("127.0.0.1".ConvertToIP(), link));
        Assert.False(await ann.CanConnect(null, link));

        await Status(bob, "1.2.3.4"); // it turned up after all
        Assert.Equal("1.2.3.4", bob.IPAddressString);
        Assert.Equal(2, events.OfType<ClientStateAuthorizeEvent>().Count());

        async Task<EFClient> Here(long id, int slot)
        {
            var client = await clients.GetUnique(id, Data.Models.Reference.Game.T6);
            client.CurrentAlias = new Data.Models.EFAlias { AliasId = client.CurrentAliasId, LinkId = client.AliasLinkId, Name = id == 1004 ? "Bob" : "Ann" };
            (client.CurrentServer, client.ClientNumber, client.State, client.ConnectionTime) = (_servers[0], slot, EFClient.ClientState.Connected, DateTime.UtcNow);
            _servers[0].Clients.Add(client);
            return client;
        }

        // what status says of them, taken in as it is when IW4MAdmin asks for it
        async Task Status(EFClient client, string address = "127.0.0.1")
        {
            var listed = new EFClient { NetworkId = client.NetworkId, CurrentAlias = new Data.Models.EFAlias { Name = client.Name, IPAddress = address.ConvertToIP() } };
            FilterStatus(_servers[0], listed, _servers[0].GetClientsAsList());
            await (Task)Method("OnClientUpdate").Invoke(_servers[0], [listed])!;
        }

        static MethodInfo Method(string name) => typeof(IW4MAdmin.IW4MServer).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    }

    private async Task<(Factory, ClientService)> Database(SqliteConnection connection, bool linking = false)
    {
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

        var clients = new ClientService(NullLogger<ClientService>.Instance, contexts, new ApplicationConfiguration { EnableImplicitAccountLinking = linking }, null!);
        ((FakeManager)(object)_manager).Clients = clients;
        return (contexts, clients);
    }

    // ---- one card ----

    [Fact]
    public void Servers_of_a_group_are_one_card_where_the_first_was()
    {
        const string a = "127.0.0.1:29861", b = "127.0.0.1:29862";
        var network = new ServerNetwork
        {
            Id = Id, Name = "Net", DisplayMap = "2 servers",
            Servers = [Item("alpha", _servers[0]), Item("gone"), Item("bravo", _servers[1])]
        };
        var asOne = network with { Id = "1:1", Servers = [Item("x")], Monitored = _servers[0] };
        var cards = ServerNetworkMerge.Cards([Info("1:1", 1), Info(a, 1, 7, 8), Info("c", 1), Info(b, 9, 8, 9)], [asOne, network], TimeSpan.FromMinutes(5));

        Assert.Equal(["1:1", Id, "c"], cards.Select(card => card.Id));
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

        var total = ServerNetworkMerge.History([Counts(10, 1, 2, 3, 4), Counts(200, 10, null, 30, null, null)], TimeSpan.FromMinutes(5));

        Assert.Equal([11, 12, 33, 34], total.Select(item => item.ClientCount));
        Assert.Empty(ServerNetworkMerge.History([[], []], TimeSpan.Zero));
    }

    [Fact]
    public void The_scoreboard_of_a_group_has_everyone_once()
    {
        ScoreboardInfo Board(params long[] ids) => new()
        {
            ServerId = "x", ServerName = "x", MapName = "x", OrderByKey = "Score", ShouldOrderDescending = true,
            ClientInfo = ids.Select(id => new ClientScoreboardInfo { ClientName = "n", ClientId = id }).ToList()
        };
        var board = ServerNetworkMerge.Merge(new ServerNetwork { Id = Id, Name = "Net" }, [Board(1, 2), Board(2, 3)]);
        Assert.Equal([1, 2, 3], board.ClientInfo.Select(client => client.ClientId));
        Assert.True(board.ShouldOrderDescending);
    }

    private static ServerNetworkMember Item(string name, Server? monitored = null) =>
        new() { ServerNetworkId = Id, Name = name, Monitored = monitored };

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
        public PenaltyService? Penalties { get; set; }
        public List<object> Events { get; } = [];
        private readonly IConfigurationHandler<ApplicationConfiguration> _settings = Create<IConfigurationHandler<ApplicationConfiguration>, Settings>();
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
            "GenerateDynamicRConParser" => Named((string)args![0]!),
            "AddServerAsync" => Add((ServerConfiguration)args![0]!),
            "RemoveServerAsync" => Remove((string)args![0]!),
            "GetPenaltyService" => Penalties,
            "GetApplicationSettings" => _settings,
            "QueueEvent" => Keep(args![0]!),
            "AddEvent" => KeepGame((GameEvent)args![0]!),
            _ => method.ReturnType == typeof(CancellationToken) ? CancellationToken.None : null
        };

        public List<GameEvent> GameEvents { get; } = [];

        public bool Fails { get; set; }
        public List<ServerConfiguration> Added { get; } = [];
        public List<string> Removed { get; } = [];

        private Task<Server?> Add(ServerConfiguration server)
        {
            lock (Added) Added.Add(server);
            return Fails ? Task.FromException<Server?>(new SharedLibraryCore.Exceptions.ServerException("down")) : Task.FromResult<Server?>(null);
        }

        private Task<bool> Remove(string id)
        {
            Removed.Add(id);
            return Task.FromResult(true);
        }

        private object? KeepGame(GameEvent item)
        {
            GameEvents.Add(item);
            return null;
        }

        private object? Keep(object item)
        {
            Events.Add(item);
            return null;
        }
    }

    public class Settings : DispatchProxy
    {
        private readonly ApplicationConfiguration _configuration = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args) => _configuration;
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
