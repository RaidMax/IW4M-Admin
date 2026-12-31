using System.Net;
using System.Reflection;
using Data.Abstractions;
using Data.Models;
using Data.Models.Client.Stats;
using Data.Models.Misc;
using Data.Models.Server;
using IW4MAdmin.Application.Misc;
using Stats.Config;
using IW4MAdmin.Plugins.Stats.Helpers;
using IW4MAdmin.Plugins.Welcome;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Dtos;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using SharedLibraryCore.Services;
using Xunit;
using EFClient = SharedLibraryCore.Database.Models.EFClient;

namespace Plulocity.Tests;

/// <summary>
/// The way of a player from one monitored server to another, from what the servers tell of them to what everyone hears:
/// of a move, and of nobody who connects or disconnects.
/// </summary>
[Collection("Shares the global translations and events")]
public class MoveTests : IAsyncLifetime
{
    private const long Ann = 735575;
    private const int Address = 16909060;
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly IManager _manager = DispatchProxy.Create<IManager, GroupTests.FakeManager>();
    private readonly Timers _time = new();
    private readonly Network _network = new();
    private Factory _contexts = null!;
    private IW4MAdmin.IW4MServer _alpha = null!, _bravo = null!;

    private GroupTests.FakeManager Fakes => (GroupTests.FakeManager)(object)_manager;
    private List<string> Heard => Fakes.Events.Select(item => item.GetType().Name.Replace("Client", "").Replace("State", "").Replace("Event", ""))
        .Concat(Fakes.GameEvents.Where(item => item.Type is GameEvent.EventType.Connect or GameEvent.EventType.Join or GameEvent.EventType.Disconnect)
            .Select(item => $"V1 {item.Type}")).ToList();
    private List<string?> Told(EFClient client) => Fakes.GameEvents.Where(item => item.Type == GameEvent.EventType.Tell && item.Target == client)
        .Select(item => item.Message ?? item.Data).ToList();

    public async Task InitializeAsync()
    {
        IManagementEventSubscriptions.ClearEventInvocations();
        Utilities.CurrentLocalization = new SharedLibraryCore.Localization.Layout(new Dictionary<string, string>
        {
            ["SERVER_REPORT_COUNT_V2"] = "{{count}} reports", ["SERVER_JOIN_OFFLINE_MESSAGES"] = "unread",
            ["PLUGINS_WELCOME_FLAG_MESSAGE"] = "{{name}} flagged for {{reason}}"
        });
        Utilities.DefaultLogger ??= NullLogger.Instance;
        await _connection.OpenAsync();
        _contexts = new Factory(new DbContextOptionsBuilder().UseSqlite(_connection).Options);
        await using (var context = _contexts.CreateContext())
        {
            await context.Database.MigrateAsync();
            var link = new EFAliasLink();
            context.Clients.Add(new Data.Models.Client.EFClient
            {
                NetworkId = Ann, GameName = Reference.Game.T6, TotalConnectionTime = 1000, AliasLink = link, Connections = 5,
                FirstConnection = DateTime.UtcNow, LastConnection = DateTime.UtcNow, Active = true,
                CurrentAlias = new EFAlias { Name = "Ann", SearchableName = "ann", Link = link, DateAdded = DateTime.UtcNow }
            });
            context.Servers.AddRange(new EFServer { ServerId = 1, Port = 1, EndPoint = "127.0.0.1:1", GameName = Reference.Game.T6 },
                new EFServer { ServerId = 2, Port = 2, EndPoint = "127.0.0.1:2", GameName = Reference.Game.T6 });
            await context.SaveChangesAsync();
        }

        Fakes.Clients = new ClientService(NullLogger<ClientService>.Instance, _contexts, new ApplicationConfiguration(), null!);
        Fakes.Penalties = new PenaltyService(_contexts, new ApplicationConfiguration());
        (_alpha, _bravo) = (Monitored("alpha", 1), Monitored("bravo", 2));
        Fakes.Servers = [_alpha, _bravo];
        _network.Members = [_alpha, _bravo];
    }

    public Task DisposeAsync()
    {
        IManagementEventSubscriptions.ClearEventInvocations();
        _connection.Dispose();
        return Task.CompletedTask;
    }

    private IW4MAdmin.IW4MServer Monitored(string name, int port)
    {
        var server = Check.Server(new EFServer { ServerId = port, Port = port, EndPoint = $"127.0.0.1:{port}" }, Reference.Game.T6);
        Set("Manager", _manager);
        Set("ResolvedIpEndPoint", new IPEndPoint(IPAddress.Loopback, port));
        Set("Hostname", name);
        Set("MaxClients", 18);
        Set("ChatHistory", new List<ChatInfo>());
        Set("Reports", new List<Report>());
        Set("CurrentMap", new Map { Name = "mp_raid", Alias = "Raid" });
        for (var i = 0; i < 18; i++) server.Clients.Add(null!);
        server.RconParser = GroupTests.Named("T6");
        SetField("_stateChecker", DispatchProxy.Create<IServerStateChecker, GroupTests.NoError>());
        SetField("_metaService", DispatchProxy.Create<IMetaServiceV2, NoMeta>());
        SetField("_serverCache", DispatchProxy.Create<ILookupCache<EFServer>, Servers>());
        SetField("_serviceProvider", new ServiceCollection().AddSingleton<IDatabaseContextFactory>(_contexts).BuildServiceProvider());
        SetField("_translationLookup", Utilities.CurrentLocalization.LocalizationIndex);
        SetField("_appConfig", new ApplicationConfiguration());
        GroupTests.SetProxiedPlayers(server, new ServerNetworks([_network], NullLogger<ServerNetworks>.Instance), _time);
        return server;

        void Set(string of, object value) => typeof(Server).GetProperty(of, Hidden)!.SetValue(server, value);
        void SetField(string of, object value) => typeof(IW4MAdmin.IW4MServer).GetField(of, Hidden)!.SetValue(server, value);
    }

    private static async Task Process(Server server, GameEvent gameEvent) => await (Task<bool>)typeof(IW4MAdmin.IW4MServer)
        .GetMethod("ProcessEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(server, [gameEvent])!;

    private static EFClient Listed(int slot, int? address = null) => new()
    {
        NetworkId = Ann, ClientNumber = slot, CurrentAlias = new EFAlias { Name = "Ann", IPAddress = address }, State = EFClient.ClientState.Connecting
    };

    // the log tells of someone who comes, or status
    private async Task<EFClient> Arrive(Server server, int slot, int? address = null)
    {
        await Process(server, new GameEvent { Type = GameEvent.EventType.PreConnect, Owner = server, Origin = Listed(slot, address) });

        foreach (var connect in Fakes.GameEvents.Where(item => item.Type == GameEvent.EventType.Connect).ToList())
        {
            await Process(connect.Owner, connect);
        }

        return server.Clients[slot];
    }

    private static Task Leave(Server server, int slot) =>
        Process(server, new GameEvent { Type = GameEvent.EventType.PreDisconnect, Owner = server, Origin = Listed(slot) });

    private void Forget()
    {
        Fakes.Events.Clear();
        Fakes.GameEvents.Clear();
    }

    /// <summary>On alpha for ten minutes, and nothing left to hear of it</summary>
    private async Task<EFClient> OnAlpha()
    {
        var client = await Arrive(_alpha, 3, Address);
        Assert.Equal(["Initialize", "Authorize", "V1 Connect", "V1 Join"], Heard.Order(StringComparer.Ordinal).OrderBy(item => item.StartsWith("V1")).ThenByDescending(item => item == "Initialize"));
        client.ConnectionTime = DateTime.UtcNow.AddSeconds(-600);
        Forget();
        return client;
    }

    private async Task<Data.Models.Client.EFClient> Saved()
    {
        await using var context = _contexts.CreateContext(false);
        return await context.Clients.SingleAsync(client => client.NetworkId == Ann);
    }

    /// <summary>Either server can be heard of first, and one that crashed never tells that they left.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_move_is_neither_a_disconnect_nor_a_connect(bool leavesFirst)
    {
        var before = await OnAlpha();
        before.Warnings = 2;
        (_network.From, _network.To) = ("alpha", "bravo");

        if (leavesFirst)
        {
            await Leave(_alpha, 3);
            Assert.Empty(_alpha.GetClientsAsList());
            Assert.Empty(Heard);
            _time.Now += TimeSpan.FromSeconds(4);
        }

        var after = await Arrive(_bravo, 5);
        if (!leavesFirst) await Leave(_alpha, 3);

        Assert.Equal(["Move"], Heard);
        var move = (ClientMoveEvent)Assert.Single(Fakes.Events);
        Assert.Equal((after, before, "alpha", "bravo", _bravo), (move.Client, move.Move.PreviousClient, move.Move.From.Name, move.Move.To.Name, move.Source));
        Assert.Empty(_alpha.GetClientsAsList());
        Assert.Same(after, Assert.Single(_bravo.GetClientsAsList()));
        Assert.Equal((Address, 2, true, EFClient.ClientState.Connected), (after.IPAddress, after.Warnings, after.IsAuthorized, after.State));
        Assert.Equal((_alpha, EFClient.ClientState.Unknown), (before.CurrentServer, before.State));
        Assert.Equal(("DISCONNECTED", "CONNECTED"), (_alpha.ChatHistory.Last().Message, _bravo.ChatHistory.Last().Message));
        Assert.Equal(("alpha", "bravo"), (_bravo.ChatHistory.Last().MovedFrom, _bravo.ChatHistory.Last().MovedTo));
        var saved = await Saved();
        Assert.Equal(6, saved.Connections); // once, for alpha
        Assert.InRange(saved.TotalConnectionTime, 1595, 1605);

        await _time.PassAsync(TimeSpan.FromMinutes(5)); // nobody waits for them any more
        Assert.Equal(["Move"], Heard);

        Forget();
        (_network.From, _network.To) = ("", "");
        await Leave(_bravo, 5);
        Assert.Equal(["Dispose", "V1 Disconnect"], Heard);
    }

    [Fact]
    public async Task Moves_there_and_back_and_on_quickly_stay_one_visit()
    {
        var first = await OnAlpha();
        (_network.From, _network.To) = ("alpha", "bravo");
        var second = await Arrive(_bravo, 5);
        (_network.From, _network.To) = ("bravo", "alpha");
        await Leave(_bravo, 5);
        var third = await Arrive(_alpha, 1);
        Assert.Equal(["Move", "Move"], Heard);
        Assert.Equal([first, second], Fakes.Events.OfType<ClientMoveEvent>().Select(item => item.Move.PreviousClient));

        // on to charlie by way of bravo, where nobody saw them
        var charlie = Monitored("charlie", 4);
        _network.Members = [_alpha, _bravo, charlie];
        (_network.From, _network.To) = ("bravo", "charlie");
        await Leave(_alpha, 1);
        await Arrive(charlie, 0);
        var last = Fakes.Events.OfType<ClientMoveEvent>().Last().Move;
        Assert.Equal((third, "alpha", "charlie"), (last.PreviousClient, last.From.Name, last.To.Name));
        Assert.Equal(["Move", "Move", "Move"], Heard);
    }

    [Fact]
    public async Task Whoever_never_arrives_has_disconnected()
    {
        await OnAlpha();
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        await _time.PassAsync(TimeSpan.FromSeconds(29));
        Assert.Empty(Heard);
        await _time.PassAsync(TimeSpan.FromSeconds(2));
        await Until(() => Heard.Count == 2);
        Assert.Equal(["Dispose", "V1 Disconnect"], Heard);
        Assert.InRange((await Saved()).TotalConnectionTime, 1560, 1605); // not the time that they were waited for

        // and connects if they come later
        Forget();
        await Arrive(_bravo, 5, Address);
        Assert.Equal(["Initialize", "Authorize", "V1 Connect", "V1 Join"], Heard);
    }

    [Fact]
    public async Task A_move_that_is_noticed_too_late_is_a_disconnect_and_a_connect()
    {
        await OnAlpha();
        await Leave(_alpha, 3); // the network does not say anything yet
        Assert.Equal(["Dispose", "V1 Disconnect"], Heard);
        Forget();
        (_network.From, _network.To) = ("alpha", "bravo");
        await Arrive(_bravo, 5, Address);
        Assert.Equal(["Initialize", "Authorize", "V1 Connect", "V1 Join"], Heard);
        Assert.Equal(7, (await Saved()).Connections);
    }

    [Fact]
    public async Task Whoever_connects_again_on_the_way_has_ended_the_old_visit_first()
    {
        await OnAlpha();
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        (_network.From, _network.To) = ("", "");
        await Arrive(_bravo, 5, Address);
        Assert.Equal(["Dispose", "Initialize", "Authorize"], Heard.Where(item => !item.StartsWith("V1")));
    }

    /// <summary>They are saved by then, as the process ends next. One who is waited for no more is ended only once</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Whoever_is_on_the_way_is_saved_when_everything_stops_or_the_server_is_removed(bool isRemoved)
    {
        await OnAlpha();
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        Assert.Empty(Heard);

        await StopMonitoring(_alpha, isRemoved);
        Assert.Equal(["Dispose", "V1 Disconnect"], Heard.Where(item => item != "MonitorStop"));
        Assert.InRange((await Saved()).TotalConnectionTime, 1560, 1605);
        await _time.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(["Dispose", "V1 Disconnect"], Heard.Where(item => item != "MonitorStop"));
    }

    /// <summary>A stop can be noticed twice: by a status that it interrupts, and at the end of the loop</summary>
    [Fact]
    public async Task Whoever_is_on_a_server_has_their_play_time_saved_once_when_everything_stops()
    {
        await OnAlpha();
        await StopMonitoring(_alpha, false);
        await StopMonitoring(_alpha, false);
        Assert.Equal(["Dispose", "MonitorStop", "V1 Disconnect"], Heard);
        Assert.InRange((await Saved()).TotalConnectionTime, 1595, 1605);
    }

    [Fact]
    public async Task Nobody_is_waited_for_by_a_server_that_has_stopped()
    {
        await OnAlpha();
        (_network.From, _network.To) = ("alpha", "bravo");
        await StopMonitoring(_alpha, true);
        await Leave(_alpha, 3);
        Assert.Equal(["Dispose", "V1 Disconnect"], Heard);
    }

    /// <summary>The end of the loop that asks a server for its status</summary>
    private async Task StopMonitoring(Server server, bool isRemoved)
    {
        var manager = (IW4MAdmin.Application.ApplicationManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IW4MAdmin.Application.ApplicationManager));
        var (stopped, removed) = (new CancellationTokenSource(), new CancellationTokenSource());
        await (isRemoved ? removed : stopped).CancelAsync();
        Set("_isRunningTokenSource", stopped);
        Set("_serverCancellationTokens", new System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> { [server.Id] = removed });
        await (Task)typeof(IW4MAdmin.Application.ApplicationManager).GetMethod("ProcessUpdateHandler", Hidden)!.Invoke(manager, [server, 0])!;

        void Set(string field, object value) => typeof(IW4MAdmin.Application.ApplicationManager).GetField(field, Hidden)!.SetValue(manager, value);
    }

    /// <summary>Nothing would check them later, as they are known to have no address</summary>
    [Fact]
    public async Task A_ban_holds_after_a_move_of_someone_without_an_address()
    {
        var before = await Arrive(_alpha, 3);
        await before.OnJoinWithoutAddress(false);
        before.State = EFClient.ClientState.Connected;
        Assert.True(before is { HasJoinedWithoutAddress: true, IPAddress: null, IsAuthorized: true });
        Forget();
        (_network.From, _network.To) = ("alpha", "bravo");
        var allowed = await Arrive(_bravo, 5);
        Assert.Equal(["Move"], Heard); // and is not announced again
        Assert.DoesNotContain(Fakes.GameEvents, item => item.Type == GameEvent.EventType.Kick);

        await using (var context = _contexts.CreateContext())
        {
            context.Penalties.Add(new EFPenalty
            {
                Type = EFPenalty.PenaltyType.TempBan, OffenderId = before.ClientId, PunisherId = before.ClientId, LinkId = before.AliasLinkId,
                Offense = "cheating", When = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1), Active = true
            });
            await context.SaveChangesAsync();
        }

        (_network.From, _network.To) = ("bravo", "alpha");
        var after = await Arrive(_alpha, 1);
        Assert.NotSame(allowed, after);
        Assert.Contains(Fakes.GameEvents, item => item.Type == GameEvent.EventType.Kick && item.Target == after);
    }

    [Fact]
    public async Task Whoever_leaves_before_the_move_is_dealt_with_was_never_there()
    {
        var before = await OnAlpha();
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        var asked = _network.Pause();
        var arrival = Arrive(_bravo, 5);
        (_network.From, _network.To) = ("", "");
        await Leave(_bravo, 5);
        Assert.Empty(Heard);
        asked.SetResult(("alpha", "bravo"));
        await arrival;

        Assert.Empty(_bravo.GetClientsAsList());
        Assert.Empty(Heard);
        await _time.PassAsync(TimeSpan.FromSeconds(31));
        await Until(() => Heard.Count == 2);
        Assert.Equal(["Dispose", "V1 Disconnect"], Heard);
        Assert.Same(before, Fakes.Events.OfType<ClientStateDisposeEvent>().Single().Client);
    }

    [Fact]
    public async Task Whoever_goes_on_before_the_move_is_dealt_with_comes_from_where_they_were_known()
    {
        var before = await OnAlpha();
        before.Warnings = 2;
        var charlie = Monitored("charlie", 4);
        _network.Members = [_alpha, _bravo, charlie];
        (_network.From, _network.To) = ("alpha", "bravo");
        var asked = _network.Pause();
        var arrival = Arrive(_bravo, 5);
        (_network.From, _network.To) = ("bravo", "charlie");
        var after = await Arrive(charlie, 0);
        asked.SetResult(("alpha", "bravo"));
        await arrival;

        Assert.Equal(["Move"], Heard);
        var move = Fakes.Events.OfType<ClientMoveEvent>().Single();
        Assert.Equal((before, after, "alpha", "charlie"), (move.Move.PreviousClient, move.Client, move.Move.From.Name, move.Move.To.Name));
        Assert.Equal((Address, 2, true), (after.IPAddress, after.Warnings, after.IsAuthorized));
        Assert.Empty(_alpha.GetClientsAsList());
        Assert.Empty(_bravo.GetClientsAsList());
        Assert.Same(after, Assert.Single(charlie.GetClientsAsList()));
    }

    /// <summary>The same for someone who is no move, and leaves while the network is asked</summary>
    [Fact]
    public async Task Whoever_leaves_before_they_are_welcomed_was_never_there()
    {
        var asked = _network.Pause();
        var arrival = Arrive(_alpha, 3, Address);
        await Leave(_alpha, 3);
        asked.SetResult(("", ""));
        await arrival;
        Assert.Empty(Heard);
        Assert.Empty(_alpha.GetClientsAsList());
    }

    /// <summary>Plugins that go by the player would lose what they have of the new visit otherwise</summary>
    [Fact]
    public async Task Whoever_joins_a_server_outside_the_network_on_the_way_has_ended_the_old_visit_first()
    {
        await OnAlpha();
        var outside = Monitored("outside", 4);
        Fakes.Servers = [_alpha, _bravo, outside];
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        (_network.From, _network.To) = ("", "");
        await Arrive(outside, 5, Address);
        await _time.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(["Dispose", "Initialize", "Authorize"], Heard.Where(item => !item.StartsWith("V1")));
    }

    /// <summary>Their address is known only after the move, so that is when everyone hears that they may be here</summary>
    [Fact]
    public async Task Someone_who_was_moved_before_they_were_let_in_is_authorized_where_they_are()
    {
        await Arrive(_alpha, 3);
        Assert.DoesNotContain("Authorize", Heard);
        Forget();
        (_network.From, _network.To) = ("alpha", "bravo");
        var after = await Arrive(_bravo, 5);
        Assert.Equal(["Move"], Heard);
        await after.OnJoin(Address, false);
        Assert.Equal(["Move", "Authorize", "V1 Join"], Heard);
    }

    /// <summary>The rest of a join is done a moment later, and they can be gone by then</summary>
    [Fact]
    public async Task Someone_who_moves_on_at_once_does_not_join_the_first_server_late()
    {
        await Process(_alpha, new GameEvent { Type = GameEvent.EventType.PreConnect, Owner = _alpha, Origin = Listed(3, Address) });
        var late = Fakes.GameEvents.Single(item => item.Type == GameEvent.EventType.Connect);
        Fakes.GameEvents.Clear();
        (_network.From, _network.To) = ("alpha", "bravo");
        var after = await Arrive(_bravo, 5);
        await Process(_alpha, late);
        Assert.Equal(["Initialize", "Move", "Authorize", "V1 Join"], Heard);
        Assert.Same(after, Fakes.Events.OfType<ClientStateAuthorizeEvent>().Single().Client);
    }

    [Fact]
    public async Task A_status_from_before_does_not_bring_them_back_but_the_log_does()
    {
        await OnAlpha();
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        Assert.True(IsHidden(_alpha));
        await Arrive(_bravo, 5);
        Assert.True(IsHidden(_alpha));
        Assert.False(IsHidden(_bravo));
        (_network.From, _network.To) = ("bravo", "alpha");
        await Arrive(_alpha, 3);
        Assert.False(IsHidden(_alpha));
        Assert.True(IsHidden(_bravo));

        static bool IsHidden(Server server) => !GroupTests.OnProxiedPlayers<IEnumerable<EFClient>>(server, "FilterStatus",
            new[] { Listed(0) }, new List<EFClient>()).Any();
    }

    [Fact]
    public async Task A_ban_from_meanwhile_holds_after_a_move()
    {
        var before = await OnAlpha();
        await using (var context = _contexts.CreateContext())
        {
            context.Penalties.Add(new EFPenalty
            {
                Type = EFPenalty.PenaltyType.Ban, OffenderId = before.ClientId, PunisherId = before.ClientId, LinkId = before.AliasLinkId,
                Offense = "cheating", When = DateTime.UtcNow, Active = true
            });
            await context.SaveChangesAsync();
        }

        (_network.From, _network.To) = ("alpha", "bravo");
        var after = await Arrive(_bravo, 5);
        Assert.Contains(Fakes.GameEvents, item => item.Type is GameEvent.EventType.Kick or GameEvent.EventType.Ban or GameEvent.EventType.TempBan && item.Target == after);
    }

    [Fact]
    public async Task Messages_are_told_of_once_and_reports_only_where_there_are_any()
    {
        await using (var context = _contexts.CreateContext())
        {
            var saved = await context.Clients.SingleAsync();
            saved.Level = EFClient.Permission.Administrator;
            context.InboxMessages.Add(new EFInboxMessage { SourceClientId = saved.ClientId, DestinationClientId = saved.ClientId, Message = "hello" });
            await context.SaveChangesAsync();
        }

        var before = await Arrive(_alpha, 3, Address);
        Assert.Equal(2, Told(before).Count);
        (_network.From, _network.To) = ("alpha", "bravo");
        var after = await Arrive(_bravo, 5);
        Assert.Empty(Told(after));

        _alpha.Reports.Add(new Report { Reason = "x" });
        (_network.From, _network.To) = ("bravo", "alpha");
        Assert.Single(Told(await Arrive(_alpha, 3)));
    }

    [Theory]
    [InlineData(EFClient.Permission.User, 0)]
    [InlineData(EFClient.Permission.Flagged, 1)]
    public async Task Only_the_admins_of_the_next_server_hear_of_a_flag_and_nobody_is_welcomed_again(EFClient.Permission level, int told)
    {
        _ = new Plugin(new WelcomeConfiguration(), _contexts, DispatchProxy.Create<IGeoLocationService, NoMeta>());
        var before = await OnAlpha();
        var admin = new EFClient { ClientId = 9, NetworkId = 9, ClientNumber = 0, CurrentServer = _bravo, Level = EFClient.Permission.Administrator, CurrentAlias = new EFAlias { Name = "Bob" } };
        _bravo.Clients[0] = admin;
        await using (var context = _contexts.CreateContext())
        {
            (await context.Clients.SingleAsync()).Level = level;
            if (told > 0) context.Penalties.Add(new EFPenalty { Type = EFPenalty.PenaltyType.Flag, OffenderId = before.ClientId, PunisherId = before.ClientId, LinkId = before.AliasLinkId, Offense = "odd", When = DateTime.UtcNow, Active = true });
            await context.SaveChangesAsync();
        }

        before.Level = level;
        (_network.From, _network.To) = ("alpha", "bravo");
        var after = await Arrive(_bravo, 5);
        foreach (var item in Fakes.Events.OfType<ManagementEvent>().ToList()) await IManagementEventSubscriptions.InvokeEventAsync(item, default);
        Assert.Equal(told, Told(admin).Count(text => text!.Contains("Ann flagged for odd")));
        Assert.Empty(Told(after));
        Assert.DoesNotContain(Fakes.GameEvents, item => item.Type == GameEvent.EventType.Broadcast);
    }

    [Fact]
    public async Task Statistics_are_saved_for_the_last_server_and_start_anew_on_the_next()
    {
        var servers = DispatchProxy.Create<ILookupCache<EFServer>, Servers>();
        var settings = new StatsConfiguration { EnableAdvancedMetrics = false };
        var stats = new StatManager(NullLogger<StatManager>.Instance, _contexts, settings, null!, servers, null!);
        _ = new IW4MAdmin.Plugins.Stats.Plugin(NullLogger<IW4MAdmin.Plugins.Stats.Plugin>.Instance, _contexts, null!, null!, null!, [], null!, null!, settings, stats);
        await stats.EnsureServerAdded(_alpha, default);
        await stats.EnsureServerAdded(_bravo, default);

        var before = await OnAlpha();
        (await stats.AddPlayer(before)).Kills = 12;
        (_network.From, _network.To) = ("alpha", "bravo");
        var after = await Arrive(_bravo, 5);
        foreach (var item in Fakes.Events.OfType<ManagementEvent>().ToList()) await IManagementEventSubscriptions.InvokeEventAsync(item, default);

        Assert.Null(before.GetAdditionalProperty<EFClientStatistics>(StatManager.CLIENT_STATS_KEY));
        Assert.Equal((0, 2L), ((await stats.AddPlayer(after)).Kills, (await stats.AddPlayer(after)).ServerId));
        await using var context = _contexts.CreateContext(false);
        Assert.Equal(12, (await context.Set<EFClientStatistics>().SingleAsync(item => item.ServerId == 1)).Kills);
    }

    [Fact]
    public async Task The_connection_history_has_the_time_on_each_server()
    {
        CollectData();
        await Arrive(_alpha, 3, Address);
        (_network.From, _network.To) = ("alpha", "bravo");
        await Arrive(_bravo, 5);
        (_network.From, _network.To) = ("", "");
        await Leave(_bravo, 5);
        foreach (var item in Fakes.Events.OfType<ManagementEvent>().ToList()) await IManagementEventSubscriptions.InvokeEventAsync(item, default);

        await using var context = _contexts.CreateContext(false);
        Assert.Equal([(1L, Reference.ConnectionType.Connect), (1L, Reference.ConnectionType.Disconnect), (2L, Reference.ConnectionType.Connect), (2L, Reference.ConnectionType.Disconnect)],
            (await context.ConnectionHistory.OrderBy(item => item.ClientConnectionId).ToListAsync()).Select(item => (item.ServerId, item.ConnectionType)));
    }

    /// <summary>Events are handled side by side, so the last one can be the first to be saved</summary>
    [Fact]
    public async Task The_connection_history_is_in_order_for_someone_who_leaves_right_after_a_move()
    {
        CollectData();
        await Arrive(_alpha, 3, Address);
        (_network.From, _network.To) = ("alpha", "bravo");
        await Arrive(_bravo, 5);
        (_network.From, _network.To) = ("", "");
        await Leave(_bravo, 5);
        foreach (var item in Fakes.Events.OfType<ManagementEvent>().Reverse()) await IManagementEventSubscriptions.InvokeEventAsync(item, default);

        await using var context = _contexts.CreateContext(false);
        Assert.Equal([(1L, Reference.ConnectionType.Connect), (1L, Reference.ConnectionType.Disconnect), (2L, Reference.ConnectionType.Connect), (2L, Reference.ConnectionType.Disconnect)],
            (await context.ConnectionHistory.OrderBy(item => item.CreatedDateTime).ToListAsync()).Select(item => (item.ServerId, item.ConnectionType)));
    }

    private void CollectData()
    {
        _ = Activator.CreateInstance(typeof(ServerDataCollector), Hidden, null,
            Arguments(typeof(ServerDataCollector).GetConstructors().Single()), null);

        object?[] Arguments(ConstructorInfo constructor) => constructor.GetParameters().Select(parameter =>
            parameter.ParameterType == typeof(IDatabaseContextFactory) ? _contexts
            : parameter.ParameterType == typeof(ApplicationConfiguration) ? new ApplicationConfiguration()
            : parameter.ParameterType == typeof(IManager) ? (object)_manager : null).ToArray();
    }

    private static async Task Until(Func<bool> isSo)
    {
        for (var i = 0; i < 200 && !isSo(); i++) await Task.Delay(10);
    }

    /// <summary>A network that says where Ann is and was</summary>
    internal sealed class Network : IServerNetworkProvider
    {
        public Server[] Members { get; set; } = [];
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        private TaskCompletionSource<(string From, string To)>? _paused;

        /// <summary>Lets the next question about a move wait for its answer</summary>
        public TaskCompletionSource<(string From, string To)> Pause() => _paused = new TaskCompletionSource<(string, string)>();

        private ServerNetwork Exported => new()
        {
            Id = "net", Name = "Net", Servers = Members.Select(server => new ServerNetworkMember { ServerNetworkId = "net", Name = server.Hostname, Monitored = server }).ToList()
        };

        public IReadOnlyList<ServerNetwork> GetNetworks() => [Exported];
        public ServerNetworkMember? Locate(EFClient client) => null;

        public async Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token)
        {
            var paused = _paused;
            _paused = null;
            var (cameFrom, wentTo) = paused is null ? (From, To) : await paused.Task;
            var network = Exported;
            var from = network.Servers.FirstOrDefault(server => server.Name == cameFrom);
            var to = network.Servers.FirstOrDefault(server => server.Monitored == client.CurrentServer);
            return from is null || to is null || wentTo != to.Name ? null : new ClientMove { Network = network, From = from, To = to };
        }

        public Task<bool> IsMovingAwayAsync(EFClient client, CancellationToken token) =>
            Task.FromResult(From != "" && To != client.CurrentServer.Hostname);

        public Task<ServerNetworkResult> MoveAsync(EFClient client, ServerNetworkMember destination, CancellationToken token) => throw new NotSupportedException();
        public Task<ServerNetworkResult> SayAsync(ServerNetworkMember server, string message, CancellationToken token) => throw new NotSupportedException();
    }

    /// <summary>Time that only passes when it is told to</summary>
    internal sealed class Timers : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(callback, state, Now + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public async Task PassAsync(TimeSpan time)
        {
            Now += time;
            foreach (var timer in _timers.Where(timer => timer.At <= Now).ToList())
            {
                _timers.Remove(timer);
                timer.Fire();
            }

            await Task.Delay(50);
        }

        private sealed class Timer(TimerCallback callback, object? state, DateTimeOffset at) : ITimer
        {
            public DateTimeOffset At => at;
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    public class Servers : DispatchProxy
    {
        private readonly List<EFServer> _all = [new() { ServerId = 1, EndPoint = "127.0.0.1:1" }, new() { ServerId = 2, EndPoint = "127.0.0.1:2" }];

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "FirstAsync" => Task.FromResult(_all.FirstOrDefault((Func<EFServer, bool>)args![0]!)),
            "GetAll" => _all,
            _ => Task.CompletedTask
        };
    }

    /// <summary>Knows nothing, and forgets everything</summary>
    public class NoMeta : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.ReturnType is { IsGenericType: true } task
            ? typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(task.GetGenericArguments()[0]).Invoke(null, [null])
            : method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
    }
}
