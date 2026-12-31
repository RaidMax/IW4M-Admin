using System.Data.Common;
using System.Net;
using System.Reflection;
using Data.Models;
using Data.Models.Server;
using IW4MAdmin.Application.Commands;
using IW4MAdmin.Application.Misc;
using IW4MAdmin.Plugins.Mute;
using IW4MAdmin.Plugins.Mute.Commands;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Data.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Dtos;
using SharedLibraryCore.Events.Game;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using SharedLibraryCore.Services;
using Xunit;
using EFClient = SharedLibraryCore.Database.Models.EFClient;
using MutePlugin = IW4MAdmin.Plugins.Mute.Plugin;

namespace Plulocity.Tests;

/// <summary>
/// What someone who is muted can and cannot do, from the command they type to what reaches others. The servers, the
/// commands, the saved data and its database are the real ones. The game is not: what it is told is written down.
/// <para>
/// Tests with the trait "Describes" = "a fault of today" pass while the fault is there. Whoever mends one turns it around.
/// </para>
/// </summary>
[Collection("Shares the global translations and events")]
public class MuteTests : IAsyncLifetime
{
    private const long Ann = 735575, Bob = 735576, Mia = 735577;
    private const int Address = 16909060;
    private const string Fault = "a fault of today";
    private const string Muted = """{"Reason":"spam","Expiration":null,"MuteState":0}""";
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly IManager _manager = DispatchProxy.Create<IManager, GroupTests.FakeManager>();
    private readonly MoveTests.Timers _time = new();
    private readonly MoveTests.Network _network = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Database _database = new();
    private readonly Dictionary<long, int> _ids = [];
    private Factory _contexts = null!;
    private MetaServiceV2 _meta = null!;
    private IW4MAdmin.IW4MServer _alpha = null!, _bravo = null!;
    private EFClient _bob = null!, _mia = null!;

    private GroupTests.FakeManager Fakes => (GroupTests.FakeManager)(object)_manager;

    public async Task InitializeAsync()
    {
        ForgetPlugins();
        Utilities.CurrentLocalization = new SharedLibraryCore.Localization.Layout(new Dictionary<string, string>
        {
            ["COMMANDS_PRIVATE_MESSAGE_FORMAT"] = "from {{name}}: {{message}}",
            ["GLOBAL_TIME_MINUTES"] = "minutes", ["GLOBAL_TIME_HOURS"] = "hours",
            ["COMMANDS_SAY_FORMAT"] = "{{name}}: {{message}}",
            ["PLUGINS_MUTE_REMAINING_TIME"] = "muted, ends {{time}}, for {{reason}}",
            ["PLUGINS_MUTE_COMMANDS_MUTEINFO_SUCCESS"] = "{{name}} is muted for {{reason}}",
            ["PLUGINS_MUTE_COMMANDS_MUTEINFO_TM_SUCCESS"] = "{{name}} is muted for {{reason}} until {{time}}"
        });
        Utilities.DefaultLogger ??= NullLogger.Instance;
        await _connection.OpenAsync();
        _contexts = new Factory(new DbContextOptionsBuilder().UseSqlite(_connection).AddInterceptors(_database).Options);
        await using (var context = _contexts.CreateContext())
        {
            await context.Database.MigrateAsync();
            // the first is IW4MAdmin itself, who ends mutes
            foreach (var (id, name, level) in new[]
                     {
                         (1L, "IW4MAdmin", EFClient.Permission.Console), (Ann, "Ann", EFClient.Permission.User),
                         (Bob, "Bob", EFClient.Permission.User), (Mia, "Mia", EFClient.Permission.Moderator)
                     })
            {
                var link = new EFAliasLink();
                var client = new Data.Models.Client.EFClient
                {
                    NetworkId = id, GameName = Reference.Game.T6, AliasLink = link, Level = level, Active = true,
                    FirstConnection = DateTime.UtcNow, LastConnection = DateTime.UtcNow,
                    CurrentAlias = new EFAlias { Name = name, SearchableName = name.ToLower(), Link = link, DateAdded = DateTime.UtcNow }
                };
                context.Clients.Add(client);
                await context.SaveChangesAsync();
                _ids[id] = client.ClientId;
            }

            context.Servers.AddRange(new EFServer { ServerId = 1, Port = 1, EndPoint = "127.0.0.1:1", GameName = Reference.Game.T6 },
                new EFServer { ServerId = 2, Port = 2, EndPoint = "127.0.0.1:2", GameName = Reference.Game.T6 });
            await context.SaveChangesAsync();
        }

        Assert.Equal(1, _ids[1]);
        _meta = new MetaServiceV2(NullLogger<MetaServiceV2>.Instance, _contexts, new ApplicationConfiguration());
        Fakes.Clients = new ClientService(NullLogger<ClientService>.Instance, _contexts, new ApplicationConfiguration(), null!);
        Fakes.Penalties = new PenaltyService(_contexts, new ApplicationConfiguration());
        (_alpha, _bravo) = (Monitored("alpha", 1), Monitored("bravo", 2));
        Fakes.Servers = [_alpha, _bravo];
        _network.Members = [_alpha, _bravo];
        await LoadMute();

        (_bob, _mia) = (await Arrive(_alpha, 1, Bob), await Arrive(_alpha, 2, Mia));
        await Poll(_alpha);
        Forget();
    }

    public Task DisposeAsync()
    {
        ForgetPlugins();
        _connection.Dispose();
        return Task.CompletedTask;
    }

    private static void ForgetPlugins()
    {
        IManagementEventSubscriptions.ClearEventInvocations();
        IGameServerEventSubscriptions.ClearEventInvocations();
        IGameEventSubscriptions.ClearEventInvocations();
        typeof(MutePlugin).GetProperty(nameof(MutePlugin.SupportedGames))!.SetValue(null, Array.Empty<Server.Game>());
    }

    /// <summary>In the order of a real start: the commands are made before any server is monitored</summary>
    private async Task LoadMute(CommandConfiguration? configuration = null)
    {
        ForgetPlugins();
        Fakes.Interceptors.Clear();
        var texts = Utilities.CurrentLocalization.LocalizationIndex;
        configuration ??= new CommandConfiguration { CommandPrefix = "!", BroadcastCommandPrefix = "@" };
        var mutes = new MuteManager(NullLogger<MuteManager>.Instance, _contexts, _meta, texts);
        Fakes.Usable =
        [
            new MuteCommand(configuration, texts, mutes), new TempMuteCommand(configuration, texts, mutes),
            new UnmuteCommand(configuration, texts, mutes), new MuteInfoCommand(configuration, texts, mutes),
            new PrivateMessageCommand(configuration, texts), new PrivateMessageAdminsCommand(configuration, texts),
            new SayCommand(configuration, texts), new ListRulesCommands(configuration, texts)
        ];
        _ = new MutePlugin(DispatchProxy.Create<IInteractionRegistration, MoveTests.NoMeta>(), null!, mutes);
        // not CancellationToken.None, for which handlers are run in another way
        await IManagementEventSubscriptions.InvokeLoadAsync(_manager, _stopping.Token);
        foreach (var server in Fakes.Servers) await StartMonitoring(server);
    }

    private static Task StartMonitoring(Server server) =>
        IGameServerEventSubscriptions.InvokeEventAsync(new MonitorStartEvent { Server = server, Source = server }, default);

    private IW4MAdmin.IW4MServer Monitored(string name, int port, Reference.Game game = Reference.Game.T6, bool canMute = true)
    {
        var server = Check.Server(new EFServer { ServerId = port, Port = port, EndPoint = $"127.0.0.1:{port}" }, game);
        Set("Manager", _manager);
        Set("ResolvedIpEndPoint", new IPEndPoint(IPAddress.Loopback, port));
        Set("Hostname", name);
        Set("MaxClients", 18);
        Set("ChatHistory", new List<ChatInfo>());
        Set("Reports", new List<Report>());
        Set("CurrentMap", new Map { Name = "mp_raid", Alias = "Raid" });
        Set("Connection", DispatchProxy.Create<IGameServerConnection, Game>());
        server.ServerConfig.Rules = [];
        _manager.GetApplicationSettings().Configuration().GlobalRules = [];
        for (var i = 0; i < 18; i++) server.Clients.Add(null!);
        server.RconParser = GroupTests.Named(name);
        if (canMute)
        {
            server.RconParser.Configuration.CommandPrefixes.Mute = "muteClient {0}"; // as Plutonium T6
            server.RconParser.Configuration.CommandPrefixes.Unmute = "unmuteClient {0}";
        }

        SetField("_stateChecker", DispatchProxy.Create<IServerStateChecker, GroupTests.NoError>());
        SetField("_metaService", _meta);
        SetField("_serverCache", DispatchProxy.Create<ILookupCache<EFServer>, MoveTests.Servers>());
        SetField("_serviceProvider", new ServiceCollection().AddSingleton<IDatabaseContextFactory>(_contexts).BuildServiceProvider());
        SetField("_translationLookup", Utilities.CurrentLocalization.LocalizationIndex);
        SetField("_appConfig", new ApplicationConfiguration());
        GroupTests.SetProxiedPlayers(server, new ServerNetworks([_network], NullLogger<ServerNetworks>.Instance), _time);
        return server;

        void Set(string of, object value) => typeof(Server).GetProperty(of, Hidden)!.SetValue(server, value);
        void SetField(string of, object value) => typeof(IW4MAdmin.IW4MServer).GetField(of, Hidden)!.SetValue(server, value);
    }

    // ---- what happens on the servers ----

    private static Game Console(Server server) => (Game)(object)server.Connection;

    private static EFClient Listed(int slot, long id, int? address = null) => new()
    {
        NetworkId = id, ClientNumber = slot, State = EFClient.ClientState.Connecting,
        CurrentAlias = new EFAlias { Name = id == Ann ? "Ann" : id == Bob ? "Bob" : "Mia", IPAddress = address }
    };

    /// <summary>The log tells of someone who joins, or who arrives from the other server</summary>
    private async Task<EFClient> Arrive(Server server, int slot, long id = Ann, int? address = Address)
    {
        await server.ExecuteEvent(new GameEvent { Type = GameEvent.EventType.PreConnect, Owner = server, Origin = Listed(slot, id, address) });
        await Hear();
        return server.Clients[slot];
    }

    private async Task Leave(Server server, int slot)
    {
        await server.ExecuteEvent(new GameEvent { Type = GameEvent.EventType.PreDisconnect, Owner = server, Origin = Listed(slot, server.Clients[slot].NetworkId) });
        await Hear();
    }

    /// <summary>Lets the plugins and the server deal with what is waiting for them</summary>
    private async Task Hear()
    {
        var (raised, connects) = (Fakes.Events.OfType<ManagementEvent>().ToList(), Fakes.GameEvents.Where(item => item.Type == GameEvent.EventType.Connect).ToList());
        Fakes.Events.Clear();
        Fakes.GameEvents.RemoveAll(connects.Contains);
        foreach (var connect in connects) await connect.Owner.ExecuteEvent(connect);
        foreach (var item in raised) await IManagementEventSubscriptions.InvokeEventAsync(item, default);
    }

    /// <summary>The server has listed its players, as it is asked to every few seconds</summary>
    private static Task Poll(Server server) => IGameServerEventSubscriptions.InvokeEventAsync(new ClientDataUpdateEvent
    {
        Clients = server.GetClientsAsList().Select(client => Listed(client.ClientNumber, client.NetworkId)).ToList(), Server = server, Source = server
    }, default);

    private static async Task Use(EFClient client, string command, bool isRemote = false)
    {
        client.CommandExecutionAttempts = 0; // they did not type fast
        await client.CurrentServer.ExecuteEvent(new ClientCommandEvent
        {
            Type = GameEvent.EventType.Command, Data = command, Message = command, Origin = client, Owner = client.CurrentServer, IsRemote = isRemote
        });
    }

    private List<string> Told(EFClient client) => Fakes.GameEvents.Where(item => item.Type == GameEvent.EventType.Tell && item.Target == client)
        .Select(item => item.Message).ToList();

    private List<string> Broadcast => Fakes.GameEvents.Where(item => item.Type == GameEvent.EventType.Broadcast).Select(item => item.Message).ToList();

    private void Forget()
    {
        Fakes.GameEvents.Clear();
        foreach (var server in Fakes.Servers) Console(server).Commands.Clear();
    }

    /// <summary>If a private message gets to Bob</summary>
    private async Task<bool> ReachesBob(EFClient from, bool isRemote = false)
    {
        Forget();
        await Use(from, "!pm Bob hello", isRemote);
        var reached = Told(_bob).Contains("from Ann: hello");
        Assert.Equal(!reached, Told(from).Contains("SERVER_COMMANDS_INTERCEPTED"));
        Assert.DoesNotContain("SERVER_ERROR_COMMAND_INGAME", Told(from));
        return reached;
    }

    private async Task<string> Info(EFClient target)
    {
        Forget();
        await Use(_mia, $"!muteinfo {target.Name}");
        return Assert.Single(Told(_mia));
    }

    private Task Save(string value) => _meta.SetPersistentMeta(MutePlugin.MuteKey, value, _ids[Ann]);
    private Task<MuteStateMeta> Saved() => _meta.GetPersistentMetaValue<MuteStateMeta>(MutePlugin.MuteKey, _ids[Ann]);
    private static MuteStateMeta? Known(EFClient client) => client.GetAdditionalProperty<MuteStateMeta>(MutePlugin.MuteKey);

    private async Task<List<EFPenalty>> Penalties()
    {
        await using var context = _contexts.CreateContext(false);
        return await context.Penalties.Where(penalty => penalty.OffenderId == _ids[Ann]).OrderBy(penalty => penalty.PenaltyId).ToListAsync();
    }

    // ---- what mute does ----

    [Fact]
    public async Task Whoever_is_muted_and_unmuted_is_so_in_the_game_and_in_the_saved_data()
    {
        var ann = await Arrive(_alpha, 3);
        await Poll(_alpha);
        Assert.True(await ReachesBob(ann));
        Assert.Equal("PLUGINS_MUTE_COMMANDS_MUTEINFO_NONE", await Info(ann));

        Forget();
        await Use(_mia, "!mute Ann spam");
        Assert.Equal(["muteClient 3"], Console(_alpha).Commands);
        Assert.Equal(["PLUGINS_MUTE_COMMANDS_MUTE_MUTED"], Told(_mia));
        Assert.Equal(["PLUGINS_MUTE_COMMANDS_MUTE_TARGET_MUTED"], Told(ann));
        Assert.Equal((MuteState.Muted, "spam", null), ((await Saved()).MuteState, (await Saved()).Reason, (await Saved()).Expiration));
        Assert.False(await ReachesBob(ann));
        Assert.Equal("Ann is muted for spam", await Info(ann));
        var penalty = Assert.Single(await Penalties());
        Assert.Equal((EFPenalty.PenaltyType.Mute, "spam", _ids[Mia], null), (penalty.Type, penalty.Offense, penalty.PunisherId, penalty.Expires));

        Forget();
        await Use(_mia, "!mute Ann again");
        Assert.Equal(["PLUGINS_MUTE_COMMANDS_MUTE_NOT_UNMUTED"], Told(_mia));
        Assert.Empty(Console(_alpha).Commands);

        Forget();
        await Use(_mia, "!unmute Ann sorry");
        Assert.Equal(["unmuteClient 3"], Console(_alpha).Commands);
        Assert.Equal(MuteState.Unmuted, (await Saved()).MuteState);
        Assert.True(await ReachesBob(ann));
        Assert.Equal("PLUGINS_MUTE_COMMANDS_MUTEINFO_NONE", await Info(ann));
        var penalties = await Penalties();
        Assert.Equal([EFPenalty.PenaltyType.Mute, EFPenalty.PenaltyType.Unmute], penalties.Select(item => item.Type));
        Assert.All(penalties, item => Assert.True(item.Expires <= DateTime.UtcNow));

        Forget();
        await Use(_mia, "!unmute Ann again");
        Assert.Equal(["PLUGINS_MUTE_COMMANDS_UNMUTE_NOT_MUTED"], Told(_mia));
    }

    /// <summary>
    /// Mute asks the system for the time, so its end is moved here and not the clock. It is noticed when the players are
    /// listed, and until then commands stay blocked
    /// </summary>
    [Fact]
    public async Task A_temporary_mute_ends_when_the_players_are_listed_after_its_time()
    {
        var ann = await Arrive(_alpha, 3);
        await Poll(_alpha);
        Forget();
        await Use(_mia, "!tempmute Ann 2h spam");
        Assert.Equal(["muteClient 3"], Console(_alpha).Commands);
        Assert.InRange((await Saved()).Expiration!.Value, DateTime.UtcNow.AddMinutes(119), DateTime.UtcNow.AddMinutes(120));
        Assert.Equal(EFPenalty.PenaltyType.TempMute, Assert.Single(await Penalties()).Type);
        Assert.StartsWith("Ann is muted for spam until ", await Info(ann));

        Forget();
        await Poll(_alpha);
        Assert.Empty(Console(_alpha).Commands);
        Assert.False(await ReachesBob(ann));

        Known(ann)!.Expiration = DateTime.UtcNow.AddSeconds(-1);
        Assert.False(await ReachesBob(ann));
        Assert.Equal("PLUGINS_MUTE_COMMANDS_MUTEINFO_NONE", await Info(ann));
        Forget();
        await Poll(_alpha);
        Assert.Equal(["unmuteClient 3"], Console(_alpha).Commands);
        Assert.Equal(["PLUGINS_MUTE_TARGET_EXPIRED"], Told(ann));
        Assert.Equal(MuteState.Unmuted, (await Saved()).MuteState);
        Assert.True(Assert.Single(await Penalties()).Expires <= DateTime.UtcNow);
        Assert.True(await ReachesBob(ann));
    }

    [Fact]
    public async Task A_temporary_mute_needs_a_time()
    {
        var ann = await Arrive(_alpha, 3);
        Forget();
        await Use(_mia, "!tempmute Ann forever spam");
        Assert.Equal(["PLUGINS_MUTE_COMMANDS_TEMPMUTE_BAD_FORMAT"], Told(_mia));
        Assert.True(await ReachesBob(ann));
    }

    /// <summary>
    /// Commands are blocked at once. The game is told only when the players are listed next, so on games that can mute,
    /// chat gets through for those seconds after every join
    /// </summary>
    [Fact]
    public async Task Whoever_was_muted_before_is_so_when_they_join_and_in_the_game_from_the_next_list_of_players()
    {
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        Assert.Contains("muted, ends PLUGINS_MUTE_NEVER, for spam", Told(ann));
        Assert.Empty(Console(_alpha).Commands);
        Assert.False(await ReachesBob(ann));
        await Poll(_alpha);
        await Poll(_alpha);
        Assert.Equal(["muteClient 3"], Console(_alpha).Commands);
    }

    [Fact]
    public async Task Someone_who_is_not_let_in_yet_is_muted_already()
    {
        await Save(Muted);
        var ann = await Arrive(_alpha, 3, address: null);
        Assert.False(ann.IsAuthorized);
        Assert.False(await ReachesBob(ann));
    }

    [Fact]
    public async Task Whoever_is_muted_while_they_are_away_is_so_when_they_join()
    {
        await Use(_mia, $"!mute @{_ids[Ann]} spam");
        Assert.Empty(Console(_alpha).Commands);
        Assert.False(await ReachesBob(await Arrive(_alpha, 3)));
    }

    [Fact]
    public async Task Whoever_is_unmuted_while_they_are_away_is_so_when_they_join()
    {
        await Save(Muted);
        await Use(_mia, $"!unmute @{_ids[Ann]} sorry");
        Assert.Equal(MuteState.Unmuting, (await Saved()).MuteState);
        var ann = await Arrive(_alpha, 3);
        Assert.Equal(["unmuteClient 3"], Console(_alpha).Commands);
        Assert.Equal(MuteState.Unmuted, (await Saved()).MuteState);
        Assert.True(await ReachesBob(ann));
    }

    [Theory]
    [InlineData("Muted", false)]
    [InlineData("Unmuted", true)]
    public async Task A_state_saved_by_an_old_version_is_taken_over(string saved, bool reaches)
    {
        await Save(saved);
        var ann = await Arrive(_alpha, 3);
        Assert.Equal(reaches, await ReachesBob(ann));
        Assert.Equal((Enum.Parse<MuteState>(saved), "PLUGINS_MUTE_MIGRATED"), ((await Saved()).MuteState, (await Saved()).Reason));
        Assert.Single(await Penalties());
    }

    /// <summary>The next server is another process that does not know of it</summary>
    [Fact]
    public async Task A_mute_goes_along_to_the_next_server()
    {
        var before = await Arrive(_alpha, 3);
        await Poll(_alpha);
        await Use(_mia, "!mute Ann spam");
        Forget();
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        var after = await Arrive(_bravo, 5);
        Assert.NotSame(before, after);
        Assert.Contains("muted, ends PLUGINS_MUTE_NEVER, for spam", Told(after));
        _bob = await Arrive(_bravo, 6, Bob);
        Assert.False(await ReachesBob(after));
        await Poll(_bravo);
        Assert.Equal(["muteClient 5"], Console(_bravo).Commands);
        Assert.Empty(Console(_alpha).Commands);
        Assert.Single(await Penalties());
    }

    [Fact]
    public async Task Whoever_is_muted_between_two_servers_is_so_on_the_next()
    {
        await Arrive(_alpha, 3);
        (_network.From, _network.To) = ("alpha", "bravo");
        await Leave(_alpha, 3);
        Assert.Equal([Bob, Mia], _alpha.GetClientsAsList().Select(client => client.NetworkId));
        await Use(_mia, $"!mute @{_ids[Ann]} spam");
        var after = await Arrive(_bravo, 5);
        _bob = await Arrive(_bravo, 6, Bob);
        Assert.False(await ReachesBob(after));
    }

    [Fact]
    public async Task Private_messages_and_broadcasts_are_blocked_and_nothing_else_is()
    {
        await LoadMute(new CommandConfiguration
        {
            CommandPrefix = "!", BroadcastCommandPrefix = "@",
            // only for two other games unless the owner says so
            Commands = { [nameof(PrivateMessageAdminsCommand)] = new CommandProperties { SupportedGames = [Server.Game.T6], MinimumPermission = EFClient.Permission.Moderator } }
        });
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        ann.Level = EFClient.Permission.Moderator;

        foreach (var (command, isBlocked) in new[]
                 {
                     ("!privatemessage Bob hello", true), ("!pm Bob hello", true), ("!PM Bob hello", true), ("!pma hello", true), ("@rules", true),
                     ("!rules", false), ("!muteinfo Bob", false),
                     ("!say hello", false) // a moderator who is muted can still say something to everyone
                 })
        {
            Forget();
            await Use(ann, command);
            Assert.Equal((command, isBlocked), (command, Told(ann).Contains("SERVER_COMMANDS_INTERCEPTED")));
            Assert.Equal(command == "!say hello" ? ["Ann: hello"] : [], Broadcast);
            Assert.Empty(Told(_bob));
        }
    }

    /// <summary>Which commands are blocked cannot be configured. They are the same ones when an owner renames them</summary>
    [Fact]
    public async Task Commands_are_blocked_by_what_they_are_and_not_by_their_name()
    {
        await LoadMute(new CommandConfiguration
        {
            CommandPrefix = "!", BroadcastCommandPrefix = "@",
            Commands = { ["PrivateMessageCommand"] = new CommandProperties { Name = "whisper", Alias = "w" } }
        });
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        Forget();
        await Use(ann, "!w Bob hello");
        Assert.Equal(["SERVER_COMMANDS_INTERCEPTED"], Told(ann));
        Assert.Empty(Told(_bob));
    }

    [Fact]
    public async Task Another_prefix_for_broadcasts_is_blocked_as_well()
    {
        _manager.GetApplicationSettings().Configuration().BroadcastCommandPrefix = "#";
        await LoadMute(new CommandConfiguration { CommandPrefix = "!", BroadcastCommandPrefix = "#" });
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        Forget();
        await Use(ann, "#rules");
        Assert.Equal(["SERVER_COMMANDS_INTERCEPTED"], Told(ann));
        Assert.Empty(Broadcast);
    }

    [Fact]
    public async Task Commands_from_the_website_are_blocked_as_well()
    {
        await Save(Muted);
        var ann = await Fakes.Clients!.Get(_ids[Ann]);
        ann.CurrentServer = _alpha;
        Assert.False(await ReachesBob(ann, true));
    }

    /// <summary>It is the game that keeps chat from others. Mute tells whoever is muted, and that is all</summary>
    [Fact]
    public async Task Whoever_chats_while_they_are_muted_is_told_so()
    {
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        Forget();
        await Chat(ann);
        Assert.Equal(["muted, ends PLUGINS_MUTE_NEVER, for spam"], Told(ann));
        await Chat(_bob);
        Assert.Empty(Told(_bob));

        static Task Chat(EFClient client) => IGameEventSubscriptions.InvokeEventAsync(new ClientMessageEvent
        {
            Type = GameEvent.EventType.Say, Origin = client, Owner = client.CurrentServer, Data = "hi", Message = "hi"
        }, default);
    }

    // ---- when something goes wrong, and the mute holds ----

    /// <summary>The state is known from the join on, so the database is not asked again</summary>
    [Fact]
    public async Task A_mute_holds_when_the_database_fails_later()
    {
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        _database.Fails = _ => true;
        Assert.False(await ReachesBob(ann));
        await Poll(_alpha);
        Assert.Equal(["muteClient 3"], Console(_alpha).Commands);
    }

    [Fact]
    public async Task Someone_who_cannot_be_loaded_is_not_there_to_type_anything()
    {
        await Save(Muted);
        _database.Fails = _ => true;
        Assert.Null(await Arrive(_alpha, 3));
    }

    [Fact]
    public async Task The_game_is_told_again_if_it_could_not_be_reached()
    {
        var ann = await Arrive(_alpha, 3);
        Console(_alpha).Fails = true;
        Forget();
        await Use(_mia, "!mute Ann spam");
        Assert.Equal(["SERVER_ERROR_COMMAND_INGAME"], Told(_mia));
        await Poll(_alpha);
        Assert.False(await ReachesBob(ann));
        Console(_alpha).Fails = false;
        await Poll(_alpha);
        Assert.Equal(["muteClient 3"], Console(_alpha).Commands);
    }

    /// <summary>The check was given a token from the start of the plugin, which must not make it fail later</summary>
    [Fact]
    public async Task A_mute_holds_while_everything_stops()
    {
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        await _stopping.CancelAsync();
        Assert.False(await ReachesBob(ann));
    }

    /// <summary>Muted is the first of the states, so a state that is not given counts as that</summary>
    [Fact]
    public async Task Whoever_has_an_empty_state_is_muted()
    {
        await Save("{}");
        Assert.False(await ReachesBob(await Arrive(_alpha, 3)));
    }

    // ---- and when it does not hold ----

    /// <summary>
    /// Between the first line in the log and the answer of the database, someone is listed without their number in the
    /// database. Whoever asks for their mute then gets "not muted", which stays with them for the whole visit, as the
    /// saved client takes over what is known of the listed one. A list of players is enough, they do not have to do anything
    /// </summary>
    [Theory]
    [Trait("Describes", Fault)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FAULT_Someone_whose_mute_is_asked_for_while_they_are_loaded_is_not_muted_until_they_join_again(bool byCommand)
    {
        await Save(Muted);
        var loaded = _database.Hold("EFClients");
        var arrival = Arrive(_alpha, 3);
        await _database.IsHeld.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var listed = _alpha.Clients[3];
        Assert.Equal((Ann, 0), (listed.NetworkId, listed.ClientId));

        if (byCommand)
        {
            listed.CurrentServer = _alpha; // the reader of the log does so
            Assert.True(await ReachesBob(listed));
        }
        else
        {
            await Poll(_alpha);
        }

        loaded.SetResult();
        var ann = await arrival;
        Assert.Equal(_ids[Ann], ann.ClientId);
        Assert.DoesNotContain(Told(ann), text => text.StartsWith("muted"));
        await Poll(_alpha);
        Assert.Empty(Console(_alpha).Commands); // so their chat is not muted by the game either
        Assert.True(await ReachesBob(ann));
        Assert.Equal("PLUGINS_MUTE_COMMANDS_MUTEINFO_NONE", await Info(ann));
        Assert.Equal(MuteState.Muted, (await Saved()).MuteState);

        await Leave(_alpha, 3);
        Assert.False(await ReachesBob(await Arrive(_alpha, 3)));
    }

    /// <summary>
    /// The check throws, and IW4MServer takes that for a yes. It takes a database that answers when they are loaded and
    /// not when their mute is, on a join as on a move. It is over as soon as the state could be read once
    /// </summary>
    [Theory]
    [Trait("Describes", Fault)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FAULT_A_command_gets_through_while_the_mute_could_not_be_read_yet(bool isMove)
    {
        await Save(Muted);
        if (isMove)
        {
            await Arrive(_alpha, 3);
            (_network.From, _network.To) = ("alpha", "bravo");
            _bob = await Arrive(_bravo, 6, Bob);
            await Poll(_bravo);
        }

        var server = isMove ? _bravo : _alpha;
        _database.Fails = text => text.Contains("\"EFMeta\"");
        var ann = await Arrive(server, 5);
        Assert.Equal((_ids[Ann], null), (ann.ClientId, Known(ann)));
        var check = Assert.Single(Fakes.Interceptors);
        Assert.Throws<SqliteException>(() => { check(new GameEvent { Origin = ann, Message = "!pm Bob hello", Extra = Fakes.Usable.OfType<PrivateMessageCommand>().Single() }); });
        Assert.True(await ReachesBob(ann));
        await Poll(server);
        Assert.Empty(Console(server).Commands);

        _database.Fails = null;
        Assert.False(await ReachesBob(ann));
        await Poll(server);
        Assert.Equal(["muteClient 5"], Console(server).Commands);
    }

    /// <summary>
    /// There is one object for each command, and it is where "is a broadcast" is kept. Whoever uses the same command
    /// anywhere before the check has read that changes it for the one who is muted
    /// </summary>
    [Fact]
    [Trait("Describes", Fault)]
    public async Task FAULT_A_broadcast_gets_through_if_someone_else_uses_the_same_command_at_that_moment()
    {
        await Save(Muted);
        var ann = await Arrive(_alpha, 3);
        Forget();
        await Use(ann, "@rules");
        Assert.Empty(Broadcast);

        // another plugin's check comes first, and the other command meanwhile
        Fakes.Interceptors.Insert(0, command =>
        {
            if (command.Origin == ann) Task.Run(() => Use(_bob, "!rules")).GetAwaiter().GetResult();
            return true;
        });
        await Use(ann, "@rules");
        Assert.Equal(["COMMANDS_RULES_NONE"], Broadcast);
    }

    /// <summary>Artificial: nothing in IW4MAdmin saves any of these</summary>
    [Theory]
    [Trait("Describes", Fault)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"MuteState\":0")]
    [InlineData("{\"MuteState\":\"Muted\"}")]
    public async Task FAULT_Whoever_has_a_damaged_state_is_not_muted(string saved)
    {
        await Save(saved);
        var ann = await Arrive(_alpha, 3);
        Assert.True(await ReachesBob(ann));
        Assert.Equal(MuteState.Unmuted, Known(ann)!.MuteState);
    }

    /// <summary>Whoever mutes is told of an error, but it looks as if it had worked until they join again</summary>
    [Fact]
    [Trait("Describes", Fault)]
    public async Task FAULT_A_mute_that_could_not_be_saved_holds_only_until_they_leave()
    {
        var ann = await Arrive(_alpha, 3);
        _database.Fails = text => text.Contains("\"EFMeta\"");
        Forget();
        await Use(_mia, "!mute Ann spam");
        _database.Fails = null;
        Assert.Equal(["SERVER_ERROR_COMMAND_INGAME"], Told(_mia));
        Assert.False(await ReachesBob(ann));
        Assert.Empty(await Penalties());
        await Leave(_alpha, 3);
        Assert.True(await ReachesBob(await Arrive(_alpha, 3)));
    }

    /// <summary>
    /// The commands ask which games can mute before any server is known, so they are there for all games. On one that
    /// cannot, whoever mutes is told of an error while commands are blocked, and a temporary mute never ends
    /// </summary>
    [Fact]
    [Trait("Describes", Fault)]
    public async Task FAULT_A_temporary_mute_does_not_end_on_a_game_that_cannot_mute()
    {
        var charlie = Monitored("charlie", 4, Reference.Game.T5, false);
        Fakes.Servers = [_alpha, _bravo, charlie];
        await StartMonitoring(charlie);
        Assert.Equal([Server.Game.T6], MutePlugin.SupportedGames);
        // they are new to this game
        var ann = await Arrive(charlie, 3);
        (_bob, _mia) = (await Arrive(charlie, 1, Bob), await Arrive(charlie, 2, Mia));
        _mia.Level = EFClient.Permission.Moderator;
        Forget();
        await Use(_mia, "!tempmute Ann 2h spam");
        Assert.Equal(["SERVER_ERROR_COMMAND_INGAME"], Told(_mia));
        Assert.Empty(Console(charlie).Commands);
        Assert.False(await ReachesBob(ann));

        Known(ann)!.Expiration = DateTime.UtcNow.AddSeconds(-1);
        await Poll(charlie);
        Assert.False(await ReachesBob(ann));
    }

    // ---- stand-ins ----

    /// <summary>What a game is told on its console</summary>
    public class Game : DispatchProxy
    {
        public List<string> Commands { get; } = [];
        public bool Fails { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IGameServerConnection.ExecuteCommandAsync)) throw new NotSupportedException(method.Name);
            if (Fails) return Task.FromException<string[]>(new NetworkException("no answer"));
            Commands.Add((string)args![0]!);
            return Task.FromResult(Array.Empty<string>());
        }
    }

    /// <summary>Lets the real database fail, or answer late, for what it is asked</summary>
    private sealed class Database : DbCommandInterceptor
    {
        private (string Table, TaskCompletionSource Until)? _held;
        public Func<string, bool>? Fails { get; set; }
        public TaskCompletionSource IsHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The next question about a table is answered when the result is set</summary>
        public TaskCompletionSource Hold(string table)
        {
            var until = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _held = ($"\"{table}\"", until);
            return until;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Fails?.Invoke(command.CommandText) is true) throw new SqliteException("database is locked", 5);

            if (_held is { } held && command.CommandText.Contains(held.Table))
            {
                _held = null;
                IsHeld.SetResult();
                await held.Until.Task;
            }

            return result;
        }
    }
}
