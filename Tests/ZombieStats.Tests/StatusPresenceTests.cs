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

/// <summary>Players the status reply leaves out although they are playing.</summary>
public class StatusPresenceTests
{
    private readonly IW4MAdmin.IW4MServer _server = Check.Server(new EFServer { ServerId = 1, Port = 28960 }, gametype: "zclassic");

    private static EFClient Player(long id, int slot) => new()
    { NetworkId = id, ClientNumber = slot, CurrentAlias = new Data.Models.EFAlias { Name = "P" + id } };

    private long[] Kept(List<EFClient> current, params EFClient[] polled) =>
        ((List<EFClient>)typeof(IW4MAdmin.IW4MServer)
            .GetMethod("KeepClientsMissingFromStatus", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_server, [current, polled.ToList()])!).Select(c => c.NetworkId).ToArray();

    [Fact]
    public void A_player_status_never_listed_stays_while_the_game_log_shows_them()
    {
        var player = Player(100, 1);
        Assert.Empty(Kept([player]));
        _server.NoteSeenInGameLog(100);
        Assert.Equal([100], Kept([player]));
    }

    [Fact]
    public void Once_listed_status_decides_when_they_leave()
    {
        var player = Player(100, 1);
        _server.NoteSeenInGameLog(100);
        Assert.Empty(Kept([player], Player(100, 1)));
        Assert.Empty(Kept([player]));
    }

    [Fact]
    public void Someone_else_in_their_slot_means_they_left()
    {
        _server.NoteSeenInGameLog(100);
        Assert.Empty(Kept([Player(100, 1)], Player(200, 1)));
    }

    [Fact]
    public void Bots_are_never_kept()
    {
        _server.NoteSeenInGameLog(-250);
        Assert.Empty(Kept([Player(-250, 6)]));
    }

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

    [Theory]
    [InlineData("870776", true)]
    [InlineData("999", false)]
    [InlineData("bot1", false)]
    [InlineData("0", false)]
    public void A_player_status_mistakes_for_a_bot_stays_but_a_real_bot_takes_the_slot(string listedId, bool kept)
    {
        var parser = Parser(new WarningLog());
        typeof(Server).GetProperty("RconParser")!.SetValue(_server, parser);
        _server.NoteSeenInGameLog(870776);
        // what the parser makes of a line without an address and with a ping of 999
        var bot = Player("P870776".GenerateGuidFromString(), 1);
        bot.CurrentAlias.Name = "P870776";
        bot.SetAdditionalProperty("BotGuid", listedId);
        Assert.True(bot.IsBot);
        Assert.Equal(kept ? [870776] : [], Kept([Player(870776, 1)], bot));
    }

    private static BaseRConParser Parser(WarningLog log)
    {
        var services = new ServiceCollection().AddTransient<IParserPatternMatcher, IW4MAdmin.Application.EventParsers.ParserPatternMatcher>().BuildServiceProvider();
        var parser = new BaseRConParser(log, new ParserRegexFactory(services));
        parser.Configuration.GuidNumberStyle = NumberStyles.Integer;
        return parser;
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
        var read = typeof(BaseRConParser).GetMethod("ClientsFromStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
        for (var i = 0; i < 2; i++) Assert.Equal([870776], ((List<EFClient>)read.Invoke(parser, [status])!).Select(c => c.NetworkId));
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
