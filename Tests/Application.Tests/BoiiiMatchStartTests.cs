using IW4MAdmin.Application.EventParsers;
using IW4MAdmin.Application.Factories;
using IW4MAdmin.Application.Plugin.CSharpScript;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events.Game;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using Xunit;

namespace Application.Tests;

public class BoiiiMatchStartTests(BoiiiMatchStartTests.Parsers parsers) : IClassFixture<BoiiiMatchStartTests.Parsers>
{
    private const string InitGame = "InitGame: map mp_apartments; gametype koth;";

    [Theory]
    [InlineData("  0:00 " + InitGame, "mp_apartments", "koth")]
    [InlineData("  0:00 InitGame: map mp_redwood; gametype sd;", "mp_redwood", "sd")]
    [InlineData("0 InitGame: map zm_test; gametype zclassic;", "zm_test", "zclassic")]
    public void ReadsSessionDataForBothEventApis(string line, string map, string mode)
    {
        var start = Assert.IsType<MatchStartEvent>(parsers.Boiii.GenerateGameEvent(line));
        Assert.Equal(GameEvent.EventType.MapChange, start.Type);
        Assert.Equal(GameEvent.EventSource.Log, start.Source);
        Assert.Equal(0L, start.GameTime);
        Assert.Equal(line.Trim().Split(' ', 2)[1], start.Data);
        Assert.Same(start.SessionData, Assert.IsType<Dictionary<string, string>>(start.Extra));
        Assert.Equal(map, start.SessionData["mapname"]);
        Assert.Equal(mode, start.SessionData["g_gametype"]);
    }

    [Fact]
    public async Task PublishesOneStartPerMatchEvenWhenTheMapRepeats()
    {
        // CoreEventHandler dispatches game events with the manager's cancellable token.
        using var lifetime = new CancellationTokenSource();
        var starts = new List<MatchStartEvent>();
        Task OnStart(MatchStartEvent start, CancellationToken token)
        {
            starts.Add(start);
            return Task.CompletedTask;
        }

        IGameEventSubscriptions.MatchStarted += OnStart;
        try
        {
            foreach (var line in new[] { "0:00 " + InitGame, "1:28 ExitLevel", "0:00 " + InitGame, "1:14 ExitLevel" })
            {
                var gameEvent = parsers.Boiii.GenerateGameEvent(line);
                await IGameEventSubscriptions.InvokeEventAsync(gameEvent, lifetime.Token);
            }

            Assert.Equal(2, starts.Count);
            Assert.NotSame(starts[0], starts[1]);
        }
        finally
        {
            IGameEventSubscriptions.MatchStarted -= OnStart;
        }
    }

    [Fact]
    public async Task RotationKeepsTheServerClockButRoundsDoNotStartNewMatches()
    {
        using var log = new TestLog(parsers.Boiii);
        var starts = await log.Append(
            "0:00 InitGame: map mp_nuketown_x; gametype tdm;",
            "3:12 InitGame: map mp_veiled; gametype dom;",
            "8:54 InitGame: map mp_sector; gametype sd;");

        Assert.Equal([0L, 192L, 534L], starts.Select(start => start.GameTime.Value));
        Assert.Empty(await log.Append("10:52 InitGame: map mp_sector; gametype sd;"));
        Assert.Empty(await log.Append("11:58 InitGame: map mp_sector; gametype sd;"));
        Assert.Single(await log.Append("12:38 InitGame: map mp_nuketown_x; gametype tdm;"));
        Assert.Single(await log.Append("12:55 InitGame: map mp_nuketown_x; gametype tdm;"));
    }

    [Fact]
    public async Task ZombiesCanReloadTheSameMapAndWriteBothHeaderFormats()
    {
        using var log = new TestLog(parsers.Boiii);
        var starts = await log.Append(
            "0:00 InitGame: map zm_zod; gametype zclassic;",
            @"0:00 InitGame: \mapname\zm_zod\g_gametype\zclassic",
            "4:56 InitGame: map zm_castle; gametype zclassic;",
            "5:50 InitGame: map zm_castle; gametype zclassic;");

        Assert.Equal([0L, 296L, 350L], starts.Select(start => start.GameTime.Value));
        Assert.Empty(await log.Append(@"5:50 InitGame: \mapname\zm_castle\g_gametype\zclassic"));
    }

    [Theory]
    [InlineData("koth")]
    [InlineData("conf")]
    [InlineData("custom")]
    public async Task LaterHeadersStartNewMatchesUnlessTheModeUsesRounds(string mode)
    {
        using var log = new TestLog(parsers.Boiii);
        var header = $"InitGame: map mp_test; gametype {mode};";
        var starts = await log.Append("0:00 " + header, "5:12 " + header, "5:12 " + header);
        Assert.Equal([0L, 312L], starts.Select(start => start.GameTime.Value));
    }

    [Theory]
    [InlineData("sd")]
    [InlineData("ctf")]
    [InlineData("ball")]
    [InlineData("dom")]
    [InlineData("escort")]
    [InlineData("dem")]
    public async Task TracksEachReaderIndependentlyAndResetsAtMatchEndOrClockReset(string mode)
    {
        using var first = new TestLog(parsers.Boiii);
        using var second = new TestLog(parsers.Boiii);
        var header = $"InitGame: map mp_test; gametype {mode};";
        Assert.Single(await first.Append("0:00 " + header));
        Assert.Single(await second.Append("0:00 " + header));
        Assert.Empty(await first.Append("1:40 " + header));
        Assert.Single(await first.Append("1:50 ExitLevel", "1:51 " + header));
        Assert.Single(await first.Append("0:00 " + header));
        Assert.Empty(await second.Append("2:00 " + header));
    }

    [Fact]
    public async Task DetectsModeChangesAndPreservesUnmappedReaders()
    {
        using var boiii = new TestLog(parsers.Boiii);
        const string classic = @"0:00 InitGame: \mapname\mp_test\g_gametype\sd";
        Assert.Single(await boiii.Append(classic));
        Assert.Single(await boiii.Append("1:45 InitGame: map mp_test; gametype dom;"));

        using var retail = new TestLog(parsers.Retail);
        Assert.Equal(2, (await retail.Append(classic, classic)).Length);
    }

    private sealed class TestLog : IDisposable
    {
        private readonly string _path = Path.GetTempFileName();
        private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        private readonly IAsyncEnumerator<GameEvent> _events;
        private Task<bool> _next;

        public TestLog(IEventParser parser)
        {
            File.WriteAllText(_path, "0:00 before\n"); // only what comes after it is new
            _events = new GameLogReaderFactory(_services).CreateGameLogReader([new Uri(_path)], parser)
                .ReadEventsAsync(null, _stop.Token).GetAsyncEnumerator();
            _next = _events.MoveNextAsync().AsTask();
        }

        public async Task<MatchStartEvent[]> Append(params string[] lines)
        {
            const string end = "end of these";
            var originalEncoding = Utilities.EncodingType;
            try
            {
                Utilities.EncodingType = System.Text.Encoding.UTF8;
                // at the same time, as an earlier one would be another match
                await File.AppendAllLinesAsync(_path, [.. lines, $"{lines[^1].Split(' ')[0]} {end}"]);
                var starts = new List<MatchStartEvent>();

                while (await _next)
                {
                    var gameEvent = _events.Current;
                    _next = _events.MoveNextAsync().AsTask();

                    if (gameEvent.Data?.Contains(end) ?? false)
                    {
                        break;
                    }

                    if (gameEvent is MatchStartEvent start)
                    {
                        starts.Add(start);
                    }
                }

                return starts.ToArray();
            }
            finally
            {
                Utilities.EncodingType = originalEncoding;
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _services.Dispose();
            File.Delete(_path);
        }
    }

    [Theory]
    [InlineData("InitGame: map ; gametype sd;")]
    [InlineData("InitGame: map mp_redwood; gametype ;")]
    [InlineData("InitGame: map mp_redwood;")]
    [InlineData("other; " + InitGame)]
    [InlineData("chat;1;abcdef;0;player;" + InitGame)]
    [InlineData("GSE;test;" + InitGame)]
    public void IgnoresMalformedOrEmbeddedStarts(string line)
    {
        Assert.IsNotType<MatchStartEvent>(parsers.Boiii.GenerateGameEvent("0:00 " + line));
    }

    [Fact]
    public void ChatCannotTriggerAMatchStart()
    {
        const string message = "InitGame: map mp_apartments";
        var chat = parsers.Boiii.GenerateGameEvent("0:03 chat;1;abcdef;0;player;" + message);
        Assert.IsType<ClientMessageEvent>(chat);
        Assert.Equal(message, chat.Message);
    }

    [Fact]
    public void RetailParserDoesNotOptIn()
    {
        Assert.IsType<GameLogEvent>(parsers.Retail.GenerateGameEvent("0:00 " + InitGame));
    }

    [Fact]
    public void PreservesStandardInitGameAndExitLevel()
    {
        foreach (var parser in new[] { parsers.Boiii, parsers.Retail })
        {
            var start = Assert.IsType<MatchStartEvent>(
                parser.GenerateGameEvent(@"1:02 InitGame: \mapname\mp_test\g_gametype\dm"));
            Assert.Equal(62L, start.GameTime);
            Assert.Equal("mp_test", start.SessionData["mapname"]);
            Assert.Equal("dm", start.SessionData["g_gametype"]);
            Assert.IsType<MatchEndEvent>(parser.GenerateGameEvent("1:28 ExitLevel"));
        }
    }

    // Exercise the shipped parser scripts through the same compiler and host as the application.
    public class Parsers : IAsyncLifetime
    {
        private readonly ServiceProvider _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(new ApplicationConfiguration { CommandPrefix = "!", BroadcastCommandPrefix = "@" })
            .AddSingleton(Substitute.For<IManager>())
            .AddSingleton(Substitute.For<IPluginImporter>())
            .AddSingleton<IParserRegexFactory, ParserRegexFactory>()
            .AddTransient<IParserPatternMatcher, ParserPatternMatcher>()
            .AddSingleton<IGameScriptEventFactory, GameScriptEventFactory>()
            .AddSingleton<CsPluginCompiler>()
            .AddSingleton<CsPluginCommandRegistrar>()
            .BuildServiceProvider();

        private CsPluginServiceHost _host;
        public IEventParser Boiii { get; private set; }
        public IEventParser Retail { get; private set; }

        public async Task InitializeAsync()
        {
            var watcher = ActivatorUtilities.CreateInstance<CsPluginFileWatcher>(_services);
            _host = ActivatorUtilities.CreateInstance<CsPluginServiceHost>(_services, watcher);
            await _host.StartAsync(CancellationToken.None);
            Boiii = _host.LoadedEventParsers.Single(parser => parser.Name == "BOIII Parser");
            Retail = _host.LoadedEventParsers.Single(parser => parser.Name == "Black Ops 3 Parser");
        }

        public Task DisposeAsync()
        {
            _host.Dispose();
            return _services.DisposeAsync().AsTask();
        }
    }
}
