using System.Globalization;
using System.Reflection;
using Data.Models.Server;
using IW4MAdmin.Application;
using IW4MAdmin.Application.Factories;
using IW4MAdmin.Application.RConParsers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Interfaces;
using Xunit;

namespace ZombieStats.Tests;

/// <summary>Who the status reply says is playing, and who is a bot.</summary>
public class StatusPresenceTests
{
    private readonly IW4MAdmin.IW4MServer _server = Check.Server(new EFServer { ServerId = 1, Port = 28960 }, gametype: "zclassic");

    private static EFClient Player(long id, int slot) => new()
    { NetworkId = id, ClientNumber = slot, CurrentAlias = new Data.Models.EFAlias { Name = "P" + id } };

    /// <summary>Some games announce their bots in the game log, so they showed until the next status check.</summary>
    [Theory]
    [InlineData(-250, true, false)]
    [InlineData(-250, false, true)]
    [InlineData(100, true, true)]
    public async Task A_bot_the_game_log_announces_is_not_let_in_while_bots_are_ignored(long id, bool ignoreBots, bool letIn)
    {
        var manager = DispatchProxy.Create<IManager, SettingsOnlyManager>();
        ((SettingsOnlyManager)(object)manager).Settings.IgnoreBots = ignoreBots;
        typeof(Server).GetProperty("Manager")!.SetValue(_server, manager);
        typeof(Server).GetProperty("ChatHistory")!.SetValue(_server, new List<SharedLibraryCore.Dtos.ChatInfo>());
        typeof(IW4MAdmin.IW4MServer).GetField("_stateChecker", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(_server, DispatchProxy.Create<IServerStateChecker, SettingsHandler>());
        _server.Clients.Add(Player(200, 0)); // a taken slot ends the join before it needs a database
        var joining = Player(id, 0);

        await (Task<bool>)typeof(IW4MAdmin.IW4MServer).GetMethod("ProcessEvent", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_server, [new GameEvent { Type = GameEvent.EventType.PreConnect, Origin = joining, Owner = _server }])!;

        Assert.Equal(letIn, joining.CurrentServer is not null);
    }

    /// <summary>
    /// A player keeps their own id however status lists the rest of their line. Taking them for a bot dropped them
    /// for their whole game when bots are ignored. The bot lines are how T4, T5 and T7 servers list theirs.
    /// </summary>
    [Theory]
    [InlineData("48", "870776", "10.0.0.1:28960", false)]
    [InlineData("48", "870776", "00000000.000000000000:-28415", false)]
    [InlineData("0", "870776", "00000000.000000000000:-28415", false)]
    [InlineData("0", "870776", "unknown", false)]
    [InlineData("999", "870776", "unknown", false)]
    [InlineData("0", "870776", "loopback", false)]
    [InlineData("CNCT", "870776", "0.0.0.0:0", false)]
    [InlineData("999", "0", "00000000.000000000000:-28415", true)]
    [InlineData("0", "0", "unknown", true)]
    [InlineData("999", "bot125", "00000000.000000000000:32000", true)]
    public void Only_the_listed_id_makes_someone_a_bot(string ping, string id, string address, bool isBot)
    {
        string[] status =
        [
            "num score ping guid   name            lastmsg address               qport rate",
            "--- ----- ---- ------ --------------- ------- --------------------- ----- -----",
            $"  1   500 {ping,4} {id} Reader          0 {address} 123 25000"
        ];
        var client = Assert.Single(Read(Parser(new WarningLog()), status));
        Assert.Equal(isBot, client.IsBot);
        Assert.Equal(isBot, client.NetworkId != 870776);
    }

    /// <summary>
    /// T7 names a bot differently in its log than in status. Their kills, and those of players who killed them, were
    /// not counted, as nobody with the logged id was on the server. Players have the same id in both.
    /// </summary>
    [Theory]
    [InlineData(Server.Game.T7, "ffffffffffffff02", "[EXE]Aimbot.exe", true)]
    [InlineData(Server.Game.T7, "ffffffffffffff00", "Aimbot.exe", true)]
    [InlineData(Server.Game.T7, "e6b01950bf5cf22c", "[EXE]Aimbot.exe", false)]
    [InlineData(Server.Game.IW5, "ffffffffffffff02", "[EXE]Aimbot.exe", false)]
    public void A_logged_bot_is_the_one_in_status(Server.Game game, string id, string name, bool isListedBot)
    {
        var listed = "Aimbot.exe".GenerateGuidFromString();
        var parser = LogParser(game);

        var kill = parser.GenerateGameEvent($"  1:00 K;{id};2;axis;{name};870776;1;allies;Reader;ar_standard;40;MOD_RIFLE_BULLET;neck");
        Assert.Equal(isListedBot, kill.Target.NetworkId == listed);
        Assert.Equal(0x870776, kill.Origin.NetworkId);

        var death = parser.GenerateGameEvent($"  1:00 K;870776;1;allies;Reader;{id};2;axis;{name};ar_standard;40;MOD_RIFLE_BULLET;neck");
        Assert.Equal(isListedBot, death.Origin.NetworkId == listed);

        var join = parser.GenerateGameEvent($"  1:00 J;{id};2;{name}");
        Assert.Equal(isListedBot, join.Origin.NetworkId == listed);
        Assert.Equal(isListedBot || id.StartsWith("ffff"), join.Origin.IsBot);
    }

    /// <summary>T7 cuts a bot's name after 14 letters in its log, so then it is the one in the same slot.</summary>
    [Theory]
    [InlineData(Server.Game.T7, "ffffffffffffff05", 5, true)]
    [InlineData(Server.Game.T7, "ffffffffffffff04", 4, false)]
    [InlineData(Server.Game.T7, "e6b01950bf5cf22c", 5, false)]
    [InlineData(Server.Game.IW5, "ffffffffffffff05", 5, false)]
    public void A_logged_bot_with_a_cut_name_is_the_one_in_its_slot(Server.Game game, string id, int slot, bool isFound)
    {
        _server.EventParser = LogParser(game);
        const string name = "ThunderCockKiller12";
        _server.Clients.Add(new EFClient { NetworkId = name.GenerateGuidFromString(), ClientNumber = 5, CurrentAlias = new Data.Models.EFAlias { Name = name } });
        var detection = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IW4MAdmin.Application.IO.GameLogEventDetection));
        typeof(IW4MAdmin.Application.IO.GameLogEventDetection).GetField("_server", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(detection, _server);
        var find = typeof(IW4MAdmin.Application.IO.GameLogEventDetection).GetMethod("FindListed", BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate<Func<EFClient, EFClient>>(detection);

        var kill = LogParser(game).GenerateGameEvent($"  1:00 K;{id};{slot};axis;[TF]ThunderCockKil;870776;1;allies;Reader;ar_standard;40;MOD_RIFLE_BULLET;neck");

        if (isFound) Assert.Equal(name, find(kill.Target).Name);
        else Assert.Throws<InvalidOperationException>(() => find(kill.Target));
    }

    private static IW4MAdmin.Application.EventParsers.BaseEventParser LogParser(Server.Game game)
    {
        var parser = new IW4MAdmin.Application.EventParsers.BaseEventParser(
            new ParserRegexFactory(new ServiceCollection().AddTransient<IParserPatternMatcher, IW4MAdmin.Application.EventParsers.ParserPatternMatcher>().BuildServiceProvider()),
            new WarningLog(), new ApplicationConfiguration(), null!) { GameName = game };
        parser.Configuration.HasSlotNumberedBots = game == Server.Game.T7; // as its parsers say
        return parser;
    }

    /// <summary>
    /// Status pads the address to 22 characters and the qport to 5, so the longest of both run together. Missing
    /// that player dropped them seconds after joining and lost their whole game.
    /// </summary>
    [Theory]
    [InlineData("170.100.100.100:-17810-22169", -22169)]
    [InlineData("170.100.100.100:-17810 -2216", -2216)]
    [InlineData("170.100.100.100:-17810 22169", 22169)]
    [InlineData("170.100.100.100:-1781022169", 22169)]
    [InlineData("170.100.100.100:-17810  2216", 2216)]
    [InlineData("170.100.100.100:28960 -22169", -22169)]
    public void An_address_that_runs_into_the_next_column_is_still_read(string columns, int qPort)
    {
        var log = new WarningLog();
        string[] status =
        [
            "num score ping guid   name            lastmsg address               qport rate",
            "--- ----- ---- ------ --------------- ------- --------------------- ----- -----",
            $"  0   500   73 871800 Reader^7                0 {columns} 25000"
        ];
        var client = Assert.Single(Read(Parser(log), status));
        Assert.Empty(log.Warnings);
        Assert.Equal(871800, client.NetworkId);
        Assert.Equal("170.100.100.100", client.IPAddressString);
        Assert.Equal(qPort, client.GetAdditionalProperty<int>("QPort"));
    }

    /// <summary>T6 lists someone who has just left without a name. Any other line that cannot be read is worth a warning.</summary>
    [Theory]
    [InlineData("  1     0   0 ZMBI 990938 1850 10.0.0.1:50104 29368 25000", 0)]
    [InlineData("  1     0   0   48 990938 1850 10.0.0.1:50104 29368 25000 ZMBI ?", 1)]
    public void Someone_who_has_left_is_no_unreadable_player(string line, int warnings)
    {
        var log = new WarningLog();
        Read(Parser(log), ["num score ping guid   name            lastmsg address               qport rate", line]);
        Assert.Equal(warnings, log.Warnings.Count);
    }

    [Theory]
    [InlineData(-257, false)]
    [InlineData(-256, true)]
    [InlineData(-245, true)]
    [InlineData(Utilities.WORLD_ID, false)]
    [InlineData(870776, false)]
    public void Bots_numbered_by_slot_are_bots(long id, bool isBot) => Assert.Equal(isBot, Player(id, 1).IsBot);

    /// <summary>Without the reply there is no telling why a player who is still playing was removed.</summary>
    [Theory]
    [InlineData(1, null, "  1   500  999 0 Someone 0 unknown 123 25000", "1   500  999 0 Someone 0 unknown 123 25000")]
    [InlineData(1, null, " 10   500   48 870777 Other 0 10.0.0.1:28960 123 25000", "nothing")]
    [InlineData(1, 167772161, "", null)]
    public void Removing_a_player_status_never_recognised_logs_their_slot(int slot, int? address, string line, string? logged)
    {
        var log = new WarningLog();
        typeof(Server).GetField("ServerLogger", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(_server, log);
        var client = Player(870776, slot);
        client.CurrentAlias.IPAddress = address;

        typeof(IW4MAdmin.IW4MServer).GetMethod("LogPlayersNeverListed", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_server, [new[] { client, Player(-250, slot) }, new[] { line }]);

        if (logged is null) Assert.Empty(log.Warnings);
        else Assert.EndsWith("slot: " + logged, Assert.Single(log.Warnings));
    }

    private static List<EFClient> Read(BaseRConParser parser, string[] status) =>
        (List<EFClient>)typeof(BaseRConParser).GetMethod("ClientsFromStatus", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(parser, [status])!;

    private static BaseRConParser Parser(WarningLog log)
    {
        var services = new ServiceCollection().AddTransient<IParserPatternMatcher, IW4MAdmin.Application.EventParsers.ParserPatternMatcher>().BuildServiceProvider();
        var parser = new BaseRConParser(log, new ParserRegexFactory(services));
        parser.Configuration.GuidNumberStyle = NumberStyles.Integer;
        return parser;
    }

    /// <summary>The parser only knows the columns it needs. Everything else is found by its name in the header.</summary>
    [Fact]
    public void Columns_the_parser_does_not_use_are_kept_by_their_name_in_the_header()
    {
        var parser = Parser(new WarningLog());
        const string line = "  0   500   48 870776 Reader                7 10.0.0.1:28960           123 25000";
        var client = Assert.Single(Read(parser, ["num score ping guid   name            lastmsg address               qport rate", line]));
        Assert.Equal((7, 123, 25000), (client.GetAdditionalProperty<int>("lastmsg"), client.GetAdditionalProperty<int>("qport"),
            client.GetAdditionalProperty<int?>("Rate")));
        Assert.Null(client.GetAdditionalProperty<object>("ping"));

        // another game, another name, and nothing in the parser had to change
        parser.Configuration.StatusHeader.Pattern = "num +score +ping +guid +name +lastmsg +address";
        client = Assert.Single(Read(parser, ["num score ping guid   name            lastmsg address               qport clan", line]));
        Assert.Equal(25000, client.GetAdditionalProperty<int>("clan"));

        // a column without a group: nobody can tell which value belongs to which name
        client = Assert.Single(Read(parser, ["num score ping guid   name            lastmsg address               qport rate team", line]));
        Assert.Null(client.GetAdditionalProperty<object>("qport"));
    }

    [Fact]
    public void An_unreadable_status_line_is_logged_once()
    {
        var log = new WarningLog();
        var parser = Parser(log);
        string[] status =
        [
            "num score ping guid   name            lastmsg address               qport rate",
            "--- ----- ---- ------ --------------- ------- --------------------- ----- -----",
            "  0   500   48 870776 Reader                0 10.0.0.1:28960           123 25000",
            "  1   500   48 870777 Lost                  0 [::1]:28960              123 25000"
        ];
        for (var i = 0; i < 2; i++) Assert.Equal([870776], Read(parser, status).Select(c => c.NetworkId));
        Assert.Contains("870777", Assert.Single(log.Warnings));
    }

    [Fact]
    public void The_start_up_list_names_the_game()
    {
        typeof(Server).GetProperty("Hostname")!.SetValue(_server, "^1[HGM] Zombies | Der Riese");
        Assert.Equal("[T5] [HGM] Zombies | Der Riese", typeof(ApplicationManager)
            .GetMethod("MonitoringName", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [_server]));
    }

    public class SettingsOnlyManager : DispatchProxy
    {
        public ApplicationConfiguration Settings { get; } = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IManager.GetApplicationSettings)) return null;
            var handler = Create<IConfigurationHandler<ApplicationConfiguration>, SettingsHandler>();
            ((SettingsHandler)(object)handler).Settings = Settings;
            return handler;
        }
    }

    public class SettingsHandler : DispatchProxy
    {
        public ApplicationConfiguration Settings { get; set; } = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == "Configuration" ? Settings : method.ReturnType == typeof(bool) ? false : null;
    }

    private sealed class WarningLog : ILogger<BaseRConParser>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        { if (level == LogLevel.Warning) Warnings.Add(format(state, ex)); }
    }
}
