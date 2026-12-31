using System.Net;
using System.Reflection;
using Data.Models.Server;
using IW4MAdmin.Plugins.Login;
using IW4MAdmin.Application.Misc;
using IW4MAdmin.Plugins.Plulocity.Configuration;
using IW4MAdmin.Plugins.Plulocity.Link;
using IW4MAdmin.Plugins.Plulocity.Models;
using IW4MAdmin.Plugins.Plulocity.Services;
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

namespace Plulocity.Tests;

/// <summary>Networks whose real servers are monitored: shown as one, counted as they are, moved between freely.</summary>
[Collection("Shares the global translations and events")]
public class GroupTests : IDisposable
{
    private const string Id = "network:127.0.0.1:1";
    private readonly NetworkService _networks = new(NullLogger<NetworkService>.Instance, new DefaultSettings());
    private readonly FakeNetwork _proxy = new(("alpha", 29861), ("bravo", 29862));
    private readonly IManager _manager = DispatchProxy.Create<IManager, FakeManager>();
    private readonly List<Server> _servers;
    private readonly NetworkConfiguration _settings;
    private readonly PlulocityConfiguration _configuration;
    private readonly ApplicationConfiguration _appConfig = new() { Servers = [] };
    private readonly NetworkGroups _groups;

    public GroupTests()
    {
        Utilities.CurrentLocalization = new SharedLibraryCore.Localization.Layout(new Dictionary<string, string>
        {
            ["WEBFRONT_PLULOCITY_SERVERS"] = "{{count}} servers",
            ["PLUGINS_PLULOCITY_WARN_UNMONITORED"] = "{{network}} lacks {{servers}}",
            ["PLUGINS_PLULOCITY_WARN_UNMANAGED"] = "{{server}} of {{network}} runs without its agent",
            ["PLUGINS_PLULOCITY_WARN_SAME_ADDRESS"] = "{{server}} of {{network}} has the address {{address}} of another"
        });
        Utilities.DefaultLogger ??= NullLogger.Instance;
        _servers = [Monitored("alpha", 29861), Monitored("bravo", 29862)];
        ((FakeManager)(object)_manager).Servers = _servers;
        ((FakeManager)(object)_manager).Parsers = [Named("Plutonium T6 Parser (2024)")];
        _settings = new NetworkConfiguration { Link = _proxy.Line };
        _configuration = new PlulocityConfiguration { Networks = [_settings] };
        _groups = new NetworkGroups(NullLogger<NetworkGroups>.Instance, _configuration, _networks,
            _appConfig, _managed = new ManagedServers(NullLogger<ManagedServers>.Instance, _appConfig, _clock), TimeProvider.System) 
            { WarningDelay = TimeSpan.Zero, PositionsDirectory = null };
    }

    private readonly ManagedServers _managed;
    private readonly Clock _clock = new();

    private class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose()
    {
        _groups.OnUnload(_manager, CancellationToken.None);
        _proxy.Dispose();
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
        SetField(server, "_appConfig", new ApplicationConfiguration());
        SetProxiedPlayers(server, new ServerNetworks([], NullLogger<ServerNetworks>.Instance));
        SetField(server, "_serviceProvider", new ServiceCollection().BuildServiceProvider());
        SetNetworks(server, () => [_groups]);
        return server;
    }

    /// <summary>Where the master server is told that players connect to these</summary>
    private static async Task<List<string>> OnMasterList(params Server[] servers)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var manager = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IW4MAdmin.Application.ApplicationManager));
        manager.GetType().GetField("_servers", hidden)!.SetValue(manager,
            new System.Collections.Concurrent.ConcurrentDictionary<string, Server>(servers.ToDictionary(server => server.Id)));

        foreach (var server in servers)
        {
            Set(server, "CurrentMap", new Map { Name = "mp_raid", Alias = "Raid" });
        }

        var api = DispatchProxy.Create<IW4MAdmin.Application.API.Master.IMasterApi, Master>();
        var type = typeof(ServerNetworks).Assembly.GetType("IW4MAdmin.Application.Misc.MasterCommunication")!;
        var logger = Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(type));
        var master = Activator.CreateInstance(type, logger, new ApplicationConfiguration(), null, api, manager);
        await (Task)type.GetMethod("UploadStatus", hidden)!.Invoke(master, null)!;
        var told = ((Master)(object)api).Told!.Servers;
        return servers.SelectMany(server => told.Where(item => item.Id == server.EndPoint))
            .Select(item => $"{item.ResolvedExternalIPAddress ?? item.IPAddress}:{item.Port}").ToList();
    }

    /// <summary>The master server, which keeps what it is told</summary>
    public class Master : DispatchProxy
    {
        public IW4MAdmin.Application.API.Master.ApiInstance? Told { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "Authenticate":
                    return Task.FromResult(new IW4MAdmin.Application.API.Master.TokenId());
                case "AddInstance":
                    Told = (IW4MAdmin.Application.API.Master.ApiInstance)args![0]!;
                    return Task.FromResult(DispatchProxy.Create<Refit.IApiResponse<IW4MAdmin.Application.API.Master.ResultMessage>, Accepted>());
                default:
                    return null;
            }
        }
    }

    public class Accepted : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(HttpStatusCode) ? HttpStatusCode.OK : null;
    }

    private static void Set(Server server, string property, object value) =>
        typeof(Server).GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(server, value);

    /// <summary>What it asks where players connect. The networks can be made after it</summary>
    internal static void SetNetworks(Server server, Func<IServerNetworkProvider[]> providers) =>
        typeof(Server).GetField("_networks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, new ServerNetworks(Later(providers), NullLogger<ServerNetworks>.Instance));

    private static IEnumerable<IServerNetworkProvider> Later(Func<IServerNetworkProvider[]> providers)
    {
        foreach (var provider in providers()) yield return provider;
    }

    /// <summary>What a server gets when it is set up, which those here are not</summary>
    internal static void SetProxiedPlayers(Server server, IServerNetworks networks, TimeProvider? time = null)
    {
        var players = new IW4MAdmin.Application.Misc.ProxiedPlayers(networks, time ?? TimeProvider.System, NullLogger<IW4MAdmin.Application.Misc.ProxiedPlayers>.Instance);
        players.Initialize((IW4MAdmin.IW4MServer)server);
        SetField(server, "<ProxiedPlayers>k__BackingField", players);
    }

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

    /// <summary>What the plugin does every few seconds, and what a server does when it is started</summary>
    private async Task Update()
    {
        await _groups.UpdateAllAsync(_manager, CancellationToken.None);
        var id = $"127.0.0.1:{_proxy.Port}";
        await FakeNetwork.Until(() => _links.TryGetValue($"network:{id}", out var link) && link.Servers.Count == _proxy.Servers.Count &&
            _proxy.Servers.All(server => link.Find(server.Name)?.Latest is { } state && Same(state, server.State)), "the link has it all");

        foreach (var server in _servers.Where(server => server.ResolvedIpEndPoint is not null && server.Connection is not LinkConnection))
        {
            if (await _groups.ConnectAsync(server, new ServerConfiguration { IPAddress = "127.0.0.1", Port = server.ResolvedIpEndPoint.Port }, CancellationToken.None) is { } connection)
            {
                Set(server, "Connection", connection);
            }
        }

        await _groups.UpdateAllAsync(_manager, CancellationToken.None);
    }

    private static bool Same(State one, State other) => Envelope.Write(one).SequenceEqual(Envelope.Write(other));

    private System.Collections.Concurrent.ConcurrentDictionary<string, NetworkLink> _links =>
        (System.Collections.Concurrent.ConcurrentDictionary<string, NetworkLink>)typeof(NetworkGroups).GetField("_links", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_groups)!;

    /// <summary>Lets the server of the network have a player, and waits until that is known</summary>
    private async Task Arrive(string name, Arrival how = Arrival.Ordinary, string from = "", ulong visit = 1)
    {
        _proxy.Happen(name, "player.joined", new PlayerJoined { Connection = visit, Id = "735575", Name = "Ann", Slot = 0, How = how, From = from });
        var linked = _links.Values.Single().Find(name)!;
        await FakeNetwork.Until(() => linked.Received.Sequence == _proxy[name].Sequence);
        await ReadAll(linked);
    }

    private static async Task ReadAll(LinkedServer linked)
    {
        using var stop = new CancellationTokenSource(200);
        try { await foreach (var _ in linked.ReadAsync(stop.Token)) { } }
        catch (OperationCanceledException) { }
    }

    private async Task<string?> Detect(EFClient client) => (await _groups.DetectMoveAsync(client, CancellationToken.None))?.From.Name;
    private List<Alert.AlertState> Alerts => ((FakeManager)(object)_manager).Alerts.Added;

    [Fact]
    public async Task A_message_to_a_monitored_server_is_sent_as_one_to_all_of_them_is()
    {
        await Update();
        _servers[0].RconParser = _servers[1].RconParser = ((FakeManager)(object)_manager).Parsers[0];
        typeof(Server).GetField("ServerLogger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_servers[1], NullLogger.Instance);
        var bravo = Assert.Single(_groups.GetNetworks()).Servers[1];
        Assert.True((await _groups.SayAsync(bravo, "hello", CancellationToken.None)).Success);
        var sent = Assert.Single(((FakeManager)(object)_manager).GameEvents);
        Assert.Equal((GameEvent.EventType.Broadcast, _servers[1]), (sent.Type, sent.Owner));
        Assert.Empty(_proxy.Received);

        _proxy.Tell("bravo", state => state.Online = false);
        await Update();
        Assert.False((await _groups.SayAsync(bravo, "hello", CancellationToken.None)).Success);
    }

    // ---- which servers belong together ----

    [Fact]
    public async Task Servers_are_matched_by_the_address_the_proxy_tells()
    {
        await Update();
        var group = Assert.Single(_groups.GetNetworks());
        Assert.Equal(("Net", "2 servers"), (group.Name, group.StatusText));
        Assert.Equal(_servers, group.Servers.Select(server => server.Monitored));
        Assert.Null(group.Monitored);
        Assert.All(_servers, server => Assert.Equal(("203.0.113.5", 29850), (server.JoinAddress!.Address, server.JoinPort)));
        Assert.Empty(Alerts);
    }

    [Fact]
    public async Task A_server_that_is_not_the_networks_stays_out_of_it()
    {
        _proxy.Tell("alpha", state => state.Address = "172.16.0.1:29861"); // the port is not enough
        await Update();
        Assert.Equal([_servers[1].Id], ServerNetworkMerge.MonitoredIds(Assert.Single(_groups.GetNetworks())));
        Assert.IsNotType<LinkConnection>(_servers[0].Connection);
        Assert.False(_networks.All.Single().IsMonitored(_networks.All.Single().Network.FindServer("alpha")!));
    }

    [Theory]
    [InlineData("127.0.0.1:29861", "10.0.0.9", "10.0.0.9:29861")]
    [InlineData("172.16.0.1:29861", "10.0.0.9", "172.16.0.1:29861")]
    [InlineData("127.0.0.1:0", "127.0.0.1", null)]
    [InlineData("", "127.0.0.1", null)]
    public void What_is_local_to_the_proxy_is_on_its_machine(string game, string proxy, string? expected) =>
        Assert.Equal(expected, KnownNetwork.GameEndPoint(game, IPAddress.Parse(proxy))?.ToString());

    [Fact]
    public async Task Two_networks_with_the_same_internal_address_are_not_mixed_up()
    {
        using var other = new FakeNetwork(("one", 29861), ("two", 29999));
        _servers.Clear();
        _configuration.Networks = [_settings, new NetworkConfiguration { Link = other.Line }];
        Assert.Equal([29861, 29862, 29999], (await Start()).Select(server => server.Port).Order());
        Assert.Contains("one", Assert.Single(Alerts).Message);
    }

    [Fact]
    public async Task Owners_are_told_of_a_line_that_was_cut_short_and_of_a_server_without_its_agent()
    {
        _configuration.Networks = [_settings, new NetworkConfiguration { Link = _proxy.Line[..40] }];
        _proxy.Tell("bravo", state => (state.Online, state.Unmanaged) = (false, true));
        await Update();
        await Update();
        Assert.Contains(Alerts, alert => alert.Message == "PLUGINS_PLULOCITY_WARN_LINK" && alert.MinimumPermission == Data.Models.Client.EFClient.Permission.Owner);
        Assert.Contains(Alerts, alert => alert.Message.Contains("runs without its agent"));
        Assert.Equal(2, Alerts.Count);
    }

    [Fact]
    public async Task A_server_that_is_no_longer_monitored_leaves_the_group()
    {
        await Update();
        var gone = _servers[1];
        _servers.Remove(gone);
        await _networks.OnMonitoringStopped(new MonitorStopEvent { Server = gone, Source = gone }, CancellationToken.None);
        Assert.Equal(new ServerJoinAddress("203.0.113.5", 29850), gone.JoinAddress); // until it is gone
        Assert.Null(gone.ProxyAddress);
        Assert.Equal([_servers[0].Id], ServerNetworkMerge.MonitoredIds(Assert.Single(_groups.GetNetworks())));
        await Update();
        Assert.Equal([_servers[0].Id], ServerNetworkMerge.MonitoredIds(Assert.Single(_groups.GetNetworks())));
    }

    [Fact]
    public async Task Servers_and_networks_can_come_and_go_while_running()
    {
        List<string> Grouped() => _groups.GetNetworks().SelectMany(ServerNetworkMerge.MonitoredIds).ToList();
        var bravo = _servers[1];
        _servers.Clear();
        await UpdateAll();
        Assert.Empty(_proxy.Came); // too early to connect

        _servers.Add(Monitored("alpha", 29861));
        await Update();
        Assert.Equal(["127.0.0.1:29861"], Grouped());
        _servers.Add(bravo);
        await Update();
        Assert.Equal(["127.0.0.1:29861", "127.0.0.1:29862"], Grouped());

        _configuration.Networks = null!; // the file was read again
        await UpdateAll();
        Assert.Empty(_groups.GetNetworks());
        Assert.All(_servers, server => Assert.Null(server.JoinPort)); // still behind the proxy, so nobody can connect to them
    }

    [Fact]
    public async Task A_new_server_gets_time_before_anyone_is_warned()
    {
        _servers.RemoveAt(1);
        _proxy["bravo"].State.Address = "nowhere"; // so it cannot be monitored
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
            await File.WriteAllTextAsync(path, """{"Networks":[{"Link":"plulocity://x","Servers":{"hub":"hub:28960"}}]}""");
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
    [InlineData("", 5, null, false)]
    [InlineData("", 60, null, true)] // the server knows that it is the proxy's, and says nothing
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
    [InlineData("10.0.0.9", "10.0.0.9")]
    [InlineData("nonsense", "127.0.0.1")]
    [InlineData("", "127.0.0.1")]
    public async Task The_address_of_the_proxy_is_the_one_each_server_sees(string seenAs, string expected)
    {
        _proxy.Tell("alpha", state => state.ProxyAddress = seenAs);
        await Update();
        Assert.Equal([expected, "127.0.0.1"], _servers.Select(server => server.ProxyAddress.ToString()));
    }

    /// <summary>As while the proxy's key is being changed.</summary>
    [Fact]
    public async Task Another_line_for_the_same_proxy_leaves_the_servers_as_they_are()
    {
        await Update();
        var before = ((LinkConnection)_servers[0].Connection).Linked;
        _settings.Link = $"{_proxy.Line},plulocity://127.0.0.1:{_proxy.Port}/{new string('n', 43)}.another";
        await Update();
        Assert.Same(before, before.Link.Find("alpha"));
        Assert.True(before.Link.IsConnected);
        Assert.Single(_proxy.Came);
        Assert.Equal(2, _networks.FindFor(_servers[0])!.Monitored.Count);

        _settings.Link = $"plulocity://127.0.0.1:{_proxy.Port}/{new string('n', 43)}.another"; // the old key is no longer good enough
        await Update();
        await FakeNetwork.Until(() => !before.Link.IsConnected);
        _settings.Link = _proxy.Line;
        await Update();
        await FakeNetwork.Until(() => before.Link.IsConnected);
        Assert.Same(before, before.Link.Find("alpha"));
    }

    [Fact]
    public async Task A_mistake_in_a_network_does_not_keep_other_servers_from_starting()
    {
        await Update();
        _settings.Parser = "Plutonium T6 Parser (2042)";
        var other = Monitored("other", 1234);
        Assert.Null(await _groups.ConnectAsync(other, new ServerConfiguration { IPAddress = "127.0.0.1", Port = 1234 }, CancellationToken.None));
    }

    [Fact]
    public async Task Players_are_moved_by_their_visit()
    {
        await Update();
        await Arrive("alpha", visit: 4711);
        _servers[0].Clients.Add(Player(_servers[0]));
        var known = _networks.FindFor(_servers[0])!;
        Assert.Equal("alpha", _networks.ServerOf(known.Id, 7)!.Name);
        Assert.True((await _networks.MoveAsync(known, _servers[0].Clients[0], known.Network.FindServer("bravo")!, CancellationToken.None)).Success);
        var sent = _proxy.Received.Last();
        Assert.Equal(("alpha", "move"), (sent.Server, sent.Type)); // another server can have a visit with the same number
        Assert.Equal((4711ul, "bravo"), (sent.Message.Read<Move>().Connection, sent.Message.Read<Move>().To));

        _proxy.Answer = _ => new Result { Outcome = Outcome.Failed, Reason = "bravo is full" };
        Assert.Equal(new ServerNetworkResult(false, "bravo is full"), await _networks.MoveAsync(known, _servers[0].Clients[0], known.Network.FindServer("bravo")!, CancellationToken.None));
    }

    // ---- servers that are monitored because of the network alone ----

    private FakeManager Fakes => (FakeManager)(object)_manager;
    private Task UpdateAll() => _groups.UpdateAllAsync(_manager, CancellationToken.None);

    /// <summary>Has the plugin notice what the proxy tells now</summary>
    private async Task Notice(string name, Action<State> change)
    {
        _proxy.Tell(name, change);
        await FakeNetwork.Until(() => _links.Values.Single().Find(name)?.Latest is { } state && Same(state, _proxy[name].State));
        await UpdateAll();
    }

    private async Task<List<ServerConfiguration>> Start() =>
        (await Task.WhenAll(_groups.GetServersAsync(_manager, CancellationToken.None))).SelectMany(servers => servers).ToList();

    private async Task<List<ServerConfiguration>> Added(int count)
    {
        for (var i = 0; i < 40 && Fakes.Added.Count < count; i++) await Task.Delay(50);
        return Fakes.Added.ToList();
    }

    [Fact]
    public async Task A_network_needs_nothing_but_its_line()
    {
        Assert.True(_groups.HasServers);
        _settings.Servers["bravo"] = new NetworkServerConfiguration { Address = "bravo:29862", PerformanceBucketCode = "zm", Rules = ["be nice"] };

        var servers = await Start();

        Assert.Equal(["127.0.0.1:29861", "bravo:29862"], servers.Select(server => $"{server.IPAddress}:{server.Port}"));
        Assert.All(servers, server => Assert.Equal("Plutonium T6 Parser (2024)", server.RConParserVersion));
        Assert.Equal(("zm", "be nice"), (servers[1].PerformanceBucketCode, servers[1].Rules[0]));

        // they are on their way, so they are neither added again nor missed
        _servers.Clear();
        await UpdateAll();
        await UpdateAll();
        Assert.Empty(Fakes.Added);
        Assert.Empty(Alerts);
    }

    [Fact]
    public async Task One_server_that_is_down_does_not_keep_the_rest_from_starting()
    {
        _proxy["alpha"].State.Online = false;
        _servers.Clear();
        Assert.Equal([29862], (await Start()).Select(server => server.Port));
        await UpdateAll();
        Assert.Empty(Fakes.Added);
        await Notice("alpha", state => state.Online = true);
        Assert.Equal(29861, Assert.Single(await Added(1)).Port);
    }

    [Fact]
    public async Task Servers_in_the_settings_are_left_to_them_but_controlled_through_the_network()
    {
        _servers.RemoveAt(1);
        _appConfig.Servers = [new ServerConfiguration { IPAddress = "localhost", Port = 29862 }]; // down, and by another name
        Assert.Equal(["127.0.0.1:29861"], (await Start()).Select(server => $"{server.IPAddress}:{server.Port}"));
        await UpdateAll();
        Assert.Empty(Fakes.Added);
        Assert.IsType<LinkConnection>(await _groups.ConnectAsync(Monitored("bravo", 29862), _appConfig.Servers[0], CancellationToken.None));
        Assert.Null(await _groups.ConnectAsync(Monitored("other", 5), new ServerConfiguration { IPAddress = "127.0.0.1", Port = 5 }, CancellationToken.None));
    }

    [Fact]
    public async Task Servers_come_and_go_with_the_network()
    {
        _servers.RemoveAt(1);
        await Update();
        Assert.Equal(29862, Assert.Single(await Added(1)).Port); // alpha is there already

        await Notice("bravo", state => state.Online = false); // only down, and then the proxy is gone for a moment
        await UpdateAll();
        _proxy.Cut();
        await UpdateAll();
        await UpdateAll();
        Assert.Empty(Fakes.Removed);
        await FakeNetwork.Until(() => _proxy.Came.Count == 2);

        _proxy.Remove("bravo");
        await FakeNetwork.Until(() => _links.Values.Single().Servers.Count == 1);
        await UpdateAll();
        Assert.Empty(Fakes.Removed);
        await UpdateAll();
        Assert.Equal("127.0.0.1:29862", Assert.Single(Fakes.Removed));

        _proxy.Add("bravo", 29862);
        await FakeNetwork.Until(() => _links.Values.Single().Servers.Count == 2);
        await UpdateAll();
        Assert.Equal(2, (await Added(2)).Count);
        _configuration.Networks = [];
        await UpdateAll();
        Assert.Equal(2, Fakes.Removed.Count);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_tried_again_but_less_and_less_often()
    {
        _servers.RemoveAt(1);
        Fakes.Fails = true;
        await Update();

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
        await Notice("bravo", state => state.Online = false); // the proxy says that it is down, so there is no point
        Assert.Equal(3, await AttemptsAfter(1));
        await Notice("bravo", state => state.Online = true);
        Assert.Equal(4, await AttemptsAfter(0));
        Assert.Empty(Fakes.Removed);
    }

    [Fact]
    public async Task Servers_of_a_network_hide_the_address_they_are_monitored_at()
    {
        var ordinary = Monitored("ordinary", 7);
        Assert.Null(ordinary.JoinAddress); // any other server is left alone
        Assert.Equal(7, ordinary.JoinPort);

        // monitored from the start, before there is a network to group it in
        var unknown = new ServerJoinAddress(null!, null);
        var (alpha, bravo) = (_servers[0], _servers[1]);
        _servers.Clear();
        await Start();
        Assert.Equal((unknown, unknown), (alpha.JoinAddress, bravo.JoinAddress));
        Assert.Empty(await OnMasterList(alpha, bravo));

        // the network is known now, but this server is not in it yet
        _servers.Add(alpha);
        await Update();
        Assert.Equal([alpha.Id], ServerNetworkMerge.MonitoredIds(Assert.Single(_groups.GetNetworks())));
        Assert.Equal(new ServerJoinAddress("203.0.113.5", 29850), bravo.JoinAddress);
        Assert.Equal(["203.0.113.5:29850", "203.0.113.5:29850", "127.0.0.1:7"], await OnMasterList(alpha, bravo, ordinary));

        // nor is it an ordinary one while it is being removed
        var removing = new List<ServerJoinAddress?>();
        Fakes.Removing = id =>
        {
            if (id == bravo.Id) removing.Add(bravo.JoinAddress);
        };
        _configuration.Networks = [];
        await UpdateAll();
        Assert.Equal([unknown], removing);
        Assert.Null(bravo.JoinAddress);
    }

    [Fact]
    public async Task A_network_whose_public_address_cannot_be_found_is_not_listed()
    {
        _proxy.Address = "0.0.0.0:29850"; // and IW4MAdmin could not find out its own
        await Update();
        Assert.Equal(new ServerJoinAddress(null!, 29850), _servers[0].JoinAddress);
        Assert.Empty(await OnMasterList(_servers[0]));
    }

    /// <summary>It is not one that was added for the network, so only its connection says that it is in there</summary>
    [Fact]
    public async Task Servers_in_the_settings_hide_their_address_too_once_they_are_controlled_through_the_network()
    {
        var bravo = _servers[1];
        _servers.Clear();
        _appConfig.Servers = [new ServerConfiguration { IPAddress = "127.0.0.1", Port = 29862 }];
        Assert.Equal([29861], (await Start()).Select(server => server.Port));
        Set(bravo, "Connection", (await _groups.ConnectAsync(bravo, _appConfig.Servers[0], CancellationToken.None))!);
        Assert.Null(bravo.JoinPort);
        Assert.Empty(await OnMasterList(bravo));

        _servers.Add(bravo);
        await Update();
        Assert.Equal(["203.0.113.5:29850"], await OnMasterList(bravo));
    }

    [Fact]
    public async Task Changed_settings_reach_the_servers()
    {
        _servers.RemoveAt(1);
        await Update();
        var bravo = Assert.Single(await Added(1));

        _settings.Servers["bravo"] = new NetworkServerConfiguration { Rules = ["new"], CustomHostname = "Bravo" };
        await UpdateAll();
        Assert.Equal(("new", "Bravo"), (bravo.Rules[0], bravo.CustomHostname));
        Assert.Empty(Fakes.Removed);

        _settings.Servers["bravo"].PerformanceBucketCode = "changed";
        await UpdateAll();
        Assert.Single(Fakes.Removed);
        await UpdateAll();
        Assert.Equal("changed", (await Added(2))[1].PerformanceBucketCode);

        // the owner takes it over
        _appConfig.Servers = [new ServerConfiguration { IPAddress = "127.0.0.1", Port = 29862 }];
        var monitored = Monitored("bravo", 29862);
        Fakes.Servers = [monitored];
        _configuration.Networks = [];
        await UpdateAll();
        Assert.Single(Fakes.Removed);
    }

    [Fact]
    public async Task A_network_that_does_not_know_the_line_is_an_error_at_the_start()
    {
        _settings.Link = _proxy.Line + "x";
        _groups.StartPatience = TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<SharedLibraryCore.Exceptions.ServerException>(Start);
    }

    [Fact]
    public void Details_of_a_server_can_be_just_an_address()
    {
        const string json = """{"Servers":{"a":"a:1","b":{"Address":"b:2","CustomHostname":"x"}}}""";
        var settings = System.Text.Json.JsonSerializer.Deserialize<NetworkConfiguration>(json)!;
        Assert.Equal(("a:1", "b:2", "x"), (settings.Servers["a"].Address, settings.Servers["b"].Address, settings.Servers["b"].CustomHostname));
        Assert.Contains(json[1..^1], System.Text.Json.JsonSerializer.Serialize(settings));
    }

    [Fact]
    public async Task A_network_of_one_server_is_shown_as_that_server()
    {
        _proxy.Servers.RemoveAt(1);
        await Update();
        var cards = ServerNetworkMerge.Cards([Info(_servers[0].Id, 1)], _groups.GetNetworks(), TimeSpan.FromMinutes(5));
        Assert.Equal(_servers[0].Id, Assert.Single(cards).Id);
    }

    internal static IRConParser Named(string name) =>
        new IW4MAdmin.Application.RConParsers.BaseRConParser(NullLogger<IW4MAdmin.Application.RConParsers.BaseRConParser>.Instance, Regexes()) { Name = name };

    internal static IW4MAdmin.Application.Factories.ParserRegexFactory Regexes() => new(new ServiceCollection()
        .AddTransient<IParserPatternMatcher, IW4MAdmin.Application.EventParsers.ParserPatternMatcher>().BuildServiceProvider());

    // ---- moves ----

    [Fact]
    public async Task The_network_says_who_was_moved()
    {
        await Update();
        await Arrive("bravo");
        Assert.Null(await Detect(Player(_servers[1]))); // they came by themselves
        await Arrive("bravo", Arrival.Moved, "alpha", 2);
        Assert.Equal("alpha", await Detect(Player(_servers[1])));
        await Arrive("bravo", Arrival.Rescued, "alpha", 3);
        Assert.True((await _groups.DetectMoveAsync(Player(_servers[1]), default))!.IsRescue);
        Assert.Null(await Detect(Player(Monitored("other", 1234))));
    }

    [Theory]
    [InlineData(Reason.LeftForAnother, true)]
    [InlineData(Reason.Quit, false)]
    [InlineData(Reason.Kicked, false)]
    public async Task Someone_who_leaves_is_only_moving_if_the_server_says_so(Reason why, bool isMoving)
    {
        await Update();
        await Arrive("alpha");
        Assert.False(await _groups.IsMovingAwayAsync(Player(_servers[0]), default)); // such as when they are kicked
        await Go(1, why);
        Assert.Equal(isMoving, await _groups.IsMovingAwayAsync(Player(_servers[0]), default));
        Assert.False(await _groups.IsMovingAwayAsync(Player(_servers[0], 99), default));
        Assert.False(await _groups.IsMovingAwayAsync(Player(Monitored("other", 1234)), default));

        // back again, that is long ago
        await Arrive("alpha", visit: 2);
        Assert.False(await _groups.IsMovingAwayAsync(Player(_servers[0]), default));

        async Task Go(ulong visit, Reason reason)
        {
            _proxy.Happen("alpha", "player.left", new PlayerLeft { Connection = visit, Why = reason });
            var linked = _links.Values.Single().Find("alpha")!;
            await FakeNetwork.Until(() => linked.Received.Sequence == _proxy["alpha"].Sequence);
            await ReadAll(linked);
        }
    }

    [Fact]
    public async Task Coming_from_a_server_that_is_not_monitored_is_a_join()
    {
        _servers.RemoveAt(0);
        await Update();
        await Arrive("bravo", Arrival.Moved, "alpha");
        Assert.Null(await Detect(Player(_servers[0])));
    }

    [Fact]
    public async Task The_login_goes_along_with_a_move_and_ends_with_the_visit()
    {
        var states = new LoginStates();
        _ = new IW4MAdmin.Plugins.Login.Plugin(new LoginConfiguration { RequirePrivilegedClientLogin = true }, states);
        var before = Player(_servers[0]);
        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateInitializeEvent { Client = before }, default);
        Assert.False(states.AuthorizedClients[7]);
        before.SetAdditionalProperty(LoginStates.LoginKey, true);
        states.AuthorizedClients[7] = true;
        await Update();
        var network = _groups.GetNetworks().Single();
        var after = Player(_servers[1]);

        await IManagementEventSubscriptions.InvokeEventAsync(new ClientMoveEvent
        {
            Client = after, Source = _servers[1],
            Move = new ClientMove { Network = network, From = network.Servers[0], To = network.Servers[1], PreviousClient = before }
        }, default);
        Assert.True(states.AuthorizedClients[7]);
        Assert.True(after.GetAdditionalProperty<bool>(LoginStates.LoginKey));

        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateDisposeEvent { Client = after }, default);
        await IManagementEventSubscriptions.InvokeEventAsync(new ClientStateInitializeEvent { Client = Player(_servers[1]) }, default);
        Assert.False(states.AuthorizedClients[7]);
    }

    private static async Task Process(Server server, GameEvent gameEvent) => await (Task<bool>)typeof(IW4MAdmin.IW4MServer)
        .GetMethod("ProcessEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(server, [gameEvent])!;

    /// <summary>An exception would let the command through</summary>
    [Fact]
    public async Task Whoever_is_not_known_to_have_logged_in_runs_no_commands()
    {
        IManagementEventSubscriptions.ClearEventInvocations(); // those of other tests
        var states = new LoginStates();
        _ = new IW4MAdmin.Plugins.Login.Plugin(new LoginConfiguration { RequirePrivilegedClientLogin = true }, states);
        await IManagementEventSubscriptions.InvokeLoadAsync(_manager, default);
        var mayRun = Assert.Single(((FakeManager)(object)_manager).Interceptors);
        var admin = Player(_servers[0]);
        admin.Level = EFClient.Permission.Administrator;
        var command = new GameEvent { Type = GameEvent.EventType.Command, Origin = admin, Extra = "a command" };
        Assert.False(mayRun(command));
        states.AuthorizedClients[7] = false;
        Assert.False(mayRun(command));
        states.AuthorizedClients[7] = true;
        Assert.True(mayRun(command));
    }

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

    // ---- names ----

    /// <summary>The game says nothing of a new name, but status and the next line of the log have it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_name_is_taken_over_and_saved_while_they_are_on(bool link)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (contexts, clients) = await Database(connection, link);
        var ann = await Joined(clients, "1.2.3.4");
        var (aliasId, linkId, count) = (ann.CurrentAliasId, ann.AliasLinkId, await Aliases());

        await Listed("Ann", "Ann");
        await Says("Ann");
        Assert.Equal((aliasId, count), (ann.CurrentAliasId, await Aliases()));
        Assert.Empty(Renames);

        await Listed("^1Jeff", "^1Jeff");
        Assert.Equal(("^1Jeff", "1.2.3.4", linkId), (ann.Name, ann.IPAddressString, ann.AliasLinkId));
        var renamed = Assert.Single(Renames);
        Assert.Equal((ann, "Ann", "^1Jeff", (object)_servers[0]), (renamed.Client, renamed.OldName, renamed.NewName, renamed.Source));
        Assert.Equal(count + 1, await Aliases());
        Assert.Equal(("Ann", "^1Jeff", ann.ClientId), _servers[0].ChatHistory.Where(chat => chat.OldName is not null)
            .Select(chat => (chat.OldName, chat.Name, chat.ClientId)).Single());
        await Says("^1Jeff");
        Assert.Single(Renames);

        // the log is first this time, and the status after it is from before
        await Says("Dave");
        Assert.Equal("Dave", _servers[0].ChatHistory[^1].Name);
        await Listed("^1Jeff");
        Assert.Equal("Dave", ann.Name);
        await Listed("Dave", "Dave");
        Assert.Equal(["^1Jeff", "Dave"], Renames.Select(item => item.NewName));
        await using var check = contexts.CreateContext(false);
        Assert.Equal("Dave", (await check.Clients.Include(client => client.CurrentAlias).SingleAsync(client => client.NetworkId == 735575)).CurrentAlias.Name);

        Task<int> Aliases() => contexts.CreateContext(false).Aliases.CountAsync();
    }

    /// <summary>Such as the same person with the id of another game</summary>
    [Fact]
    public async Task A_name_is_saved_once_also_if_another_at_the_same_address_has_it()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (contexts, clients) = await Database(connection);
        await using (var context = contexts.CreateContext())
        {
            context.Aliases.Add(new Data.Models.EFAlias
            {
                Name = "Jeff", SearchableName = "jeff", IPAddress = "1.2.3.4".ConvertToIP(), Link = new Data.Models.EFAliasLink(), DateAdded = DateTime.UtcNow
            });
            await context.SaveChangesAsync();
        }

        var ann = await Joined(clients, "1.2.3.4");
        foreach (var name in new[] { "Ann", "Jeff", "Ann", "Jeff" }) await Listed(name);
        await using var check = contexts.CreateContext(false);
        Assert.Equal(["Ann", "Jeff"], (await check.Aliases.Where(alias => alias.LinkId == ann.AliasLinkId).Select(alias => alias.Name).ToListAsync()).Order());
        Assert.Equal(3, Renames.Count);
    }

    [Fact]
    public async Task What_a_log_adds_to_names_is_no_new_name()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (_, clients) = await Database(connection);
        var ann = await Joined(clients, "1.2.3.4");
        await Listed("Ann");
        foreach (var name in new[] { "[TAG]Ann", "[NEW]Ann", "[NEW]Jeff" }) await Says(name);
        Assert.Equal("Ann", ann.Name);
        await Listed("Jeff", "Jeff");
        await Says("[NEW]Jeff");
        Assert.Equal("Jeff", Assert.Single(Renames).NewName);
    }

    [Fact]
    public async Task Long_names_are_the_same_however_they_are_cut()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (_, clients) = await Database(connection);
        const string name = "ABCDEFGHIJKLMNOPQRSTUVWXYZ"; // longer than what is kept of it
        var ann = await Joined(clients, "1.2.3.4", name);
        Assert.EndsWith("...", ann.Name);
        await Listed(name, name);
        await Says(name);
        await Listed(name + "12", name + "12");
        Assert.Empty(Renames);
        Assert.Equal(24, ann.Name.Length);
    }

    /// <summary>The log has another name for someone who has just come than status does a moment later.</summary>
    [Fact]
    public async Task Someone_who_is_still_joining_is_saved_once_with_the_name_they_have_then()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (contexts, clients) = await Database(connection);
        var client = await Joined(clients, null, "Unknown Soldier");
        await Listed("Amos");
        Assert.Equal(("Amos", "1.2.3.4"), (client.Name, client.IPAddressString));
        Assert.Empty(Renames);
        await using (var check = contexts.CreateContext(false))
            Assert.Equal(["Amos", "Ann"], await check.Aliases.Select(alias => alias.Name).OrderBy(name => name).ToListAsync());

        client.State = EFClient.ClientState.Connecting;
        await Listed("Jeff");
        Assert.Equal("Amos", client.Name);
        client.State = EFClient.ClientState.Connected;
        await Listed("Jeff");
        Assert.Equal("Jeff", client.Name);
    }

    [Fact]
    public async Task Whoever_is_known_by_their_name_keeps_it()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var (_, clients) = await Database(connection);
        var ann = await Joined(clients, "1.2.3.4");
        ann.NetworkId = "Ann".GenerateGuidFromString();
        await Listed("^1Ann", "^2Ann", "Jeff");
        ann.NetworkId = 735575;
        ann.ClientNumber = 4; // someone with the same id in another slot
        await Listed("Jeff");
        ann.ClientNumber = 0;
        await Listed("", " ");
        Assert.Equal("Ann", ann.Name);
        Assert.Empty(Renames);
    }

    private List<ClientNameChangeEvent> Renames => ((FakeManager)(object)_manager).Events.OfType<ClientNameChangeEvent>().ToList();

    /// <summary>Someone who is on the first server, with their address if it is known already</summary>
    private async Task<EFClient> Joined(ClientService clients, string? address, string name = "Ann")
    {
        ((FakeManager)(object)_manager).Penalties = new PenaltyService(((Factory)typeof(ClientService)
            .GetField("_contextFactory", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(clients)!), new ApplicationConfiguration());
        var client = await clients.GetUnique(735575, Data.Models.Reference.Game.T6);
        client.CurrentAlias = new Data.Models.EFAlias { AliasId = client.CurrentAliasId, LinkId = client.AliasLinkId, Name = name };
        (client.CurrentServer, client.ClientNumber, client.State) = (_servers[0], 0, EFClient.ClientState.Connected);
        _servers[0].Clients.Add(client);
        if (address is not null) await client.OnJoin(address.ConvertToIP(), false);
        return client;
    }

    private async Task Listed(params string[] names)
    {
        foreach (var name in names)
        {
            await Process(_servers[0], new GameEvent
            {
                Type = GameEvent.EventType.Update, Owner = _servers[0], Origin = new EFClient
                {
                    NetworkId = _servers[0].Clients[0].NetworkId, ClientNumber = 0,
                    CurrentAlias = new Data.Models.EFAlias { Name = name, IPAddress = "1.2.3.4".ConvertToIP() }
                }
            });
        }
    }

    private Task Says(string name) => Process(_servers[0], new SharedLibraryCore.Events.Game.ClientMessageEvent
    {
        Type = GameEvent.EventType.Say, Owner = _servers[0], Origin = _servers[0].Clients[0], Source = GameEvent.EventSource.Log,
        Data = "hello", ClientName = name, ClientSlotNumber = 0
    });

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
            Id = Id, Name = "Net", StatusText = "2 servers",
            Servers = [Item("alpha", _servers[0]), Item("gone"), Item("bravo", _servers[1])]
        };
        var asOne = network with { Id = "1:1", Servers = [Item("x")], Monitored = _servers[0] };
        var cards = ServerNetworkMerge.Cards([Info("1:1", 1), Info(a, 1, 7, 8), Info("c", 1), Info(b, 9, 8, 9)], [asOne, network], TimeSpan.FromMinutes(5));

        Assert.Equal(["1:1", Id, "c"], cards.Select(card => card.Id));
        Assert.Equal(["1:1", Id, "c"], ServerNetworkMerge.CardIds(["1:1", a, "c", b], [asOne, network]));
        var card = cards[1];
        Assert.Equal(("Net", "2 servers", 36, 3), (card.Name, card.StatusText, card.MaxClients, card.ClientCount));
        Assert.Equal([7, 8, 9], card.Players.Select(player => player.ClientId).Order());
        Assert.Equal([1, 1, 9, 9], card.ChatHistory.Select(chat => chat.Time.Minute));
    }

    [Fact]
    public async Task Cards_follow_servers_that_come_and_go_and_stay_in_their_order()
    {
        List<ServerInfo> shown = [Info("a", 1), Info("b", 1), Info("c", 1)];
        Assert.Same(shown, await shown.FollowAsync(["c", "a", "b"], () => throw new InvalidOperationException()));

        var now = await shown.FollowAsync(["d", "c", "a"], () => Task.FromResult<List<ServerInfo>>([Info("d", 1), Info("c", 1), Info("a", 1)]));
        Assert.Equal(["a", "c", "d"], now.Select(server => server.Id));
    }

    [Fact]
    public async Task What_happened_on_a_network_stays_until_someone_joins_it_empty()
    {
        await Update();
        foreach (var server in _servers) SetProxiedPlayers(server, new ServerNetworks([_groups], NullLogger<ServerNetworks>.Instance));
        var (alpha, bravo) = (_servers[0], _servers[1]);
        void Happen(Server server, int count) => server.ChatHistory.AddRange(Enumerable.Range(0, count).Select(i => new ChatInfo { ClientId = i }));
        void Trim(Server server) => ProxiedPlayers.PropertyType.GetMethod("TrimChatHistory")!.Invoke(ProxiedPlayers.GetValue(server), []);
        void Connecting(Server server, EFClient client) => ProxiedPlayers.PropertyType.GetMethod("OnConnecting")!.Invoke(ProxiedPlayers.GetValue(server), [client]);

        // the only one is on their way to the other server
        Happen(alpha, 7);
        Trim(alpha);
        Assert.Equal([2, 3, 4, 5, 6], alpha.ChatHistory.Select(chat => chat.ClientId));

        var ann = Player(bravo);
        Trim(alpha);
        Assert.Equal(5, alpha.ChatHistory.Count);

        // someone new, while another is on
        bravo.Clients.Add(ann);
        Connecting(alpha, new EFClient { NetworkId = 99 });
        Assert.Equal(5, alpha.ChatHistory.Count);

        // and as the first
        bravo.Clients.Clear();
        Happen(bravo, 3);
        Connecting(bravo, new EFClient { NetworkId = 99 });
        Assert.Empty(alpha.ChatHistory);
        Assert.Empty(bravo.ChatHistory);
    }

    [Theory]
    [InlineData(-2, true)]
    [InlineData(3, true)]
    [InlineData(-90, false)] // that was another time
    public void Someone_who_was_moved_has_not_left_the_network(int seconds, bool isMove)
    {
        var at = new DateTime(2026, 1, 1, 0, 10, 0);
        var alpha = Info("127.0.0.1:29861", 1);
        var bravo = Info("127.0.0.1:29862", 1);
        alpha.ChatHistory = [Left(7, seconds), Left(8, 0)];
        bravo.ChatHistory = [Left(7, 1), new ChatInfo { ClientId = 7, Message = "CONNECTED", MovedFrom = "alpha", MovedTo = "bravo", Time = at }];

        var card = ServerNetworkMerge.Merge(new ServerNetwork { Id = Id, Name = "Net", Servers = [Item("alpha", _servers[0]), Item("bravo", _servers[1])] },
            [alpha, bravo], TimeSpan.FromMinutes(5));
        Assert.Equal(isMove, !card.ChatHistory.Contains(alpha.ChatHistory[0]));
        Assert.Contains(alpha.ChatHistory[1], card.ChatHistory);
        Assert.Equal(bravo.ChatHistory, card.ChatHistory.Where(bravo.ChatHistory.Contains).OrderBy(chat => chat.MovedFrom is not null));

        ChatInfo Left(int id, int after) => new() { ClientId = id, Message = "DISCONNECTED", Time = at.AddSeconds(after) };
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
        public IList<IManagerCommand> Usable { get; set; } = [];
        public ClientService? Clients { get; set; }
        public PenaltyService? Penalties { get; set; }
        public List<Func<GameEvent, bool>> Interceptors { get; } = [];
        public List<object> Events { get; } = [];
        private readonly IConfigurationHandler<ApplicationConfiguration> _settings = Create<IConfigurationHandler<ApplicationConfiguration>, Settings>();
        public AlertList Alerts { get; }
        private readonly IAlertManager _alerts = Create<IAlertManager, AlertList>();
        public FakeManager() => Alerts = (AlertList)(object)_alerts;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_ProcessingEvents" => Activator.CreateInstance(typeof(System.Collections.Concurrent.ConcurrentDictionary<,>).MakeGenericType(method.ReturnType.GetGenericArguments())),
            "GetServers" or "get_Servers" => Servers.ToList(),
            "get_AdditionalRConParsers" => Parsers,
            "get_AlertManager" => _alerts,
            "get_Commands" => Usable,
            "get_Plugins" => Array.Empty<IPlugin>(),
            "GetActiveClients" => Active.ToList(),
            "GetClientService" => Clients,
            "FindActiveClient" => Servers.SelectMany(server => server.GetClientsAsList()).FirstOrDefault(client => client.NetworkId == ((EFClient)args![0]!).NetworkId) ?? args[0],
            "GenerateDynamicRConParser" => Named((string)args![0]!),
            "AddServerAsync" => Add((ServerConfiguration)args![0]!),
            "RemoveServerAsync" => Remove((string)args![0]!),
            "GetPenaltyService" => Penalties,
            "get_CommandInterceptors" => Interceptors,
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

        public Action<string>? Removing { get; set; }

        private Task<bool> Remove(string id)
        {
            Removing?.Invoke(id);
            Removed.Add(id);
            return Task.FromResult(true);
        }

        /// <summary>Where replies to a command go</summary>
        public List<string>? Told { get; set; }

        private object? KeepGame(GameEvent item)
        {
            if (item.Type == GameEvent.EventType.Tell) Told?.Add(item.Data);
            GameEvents.Add(item);
            if (item.Type == GameEvent.EventType.Disconnect) item.Complete(); // a server that stops waits for it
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
