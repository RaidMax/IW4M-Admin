using Data.Abstractions;
using Data.Models.Server;
using IW4MAdmin;
using IW4MAdmin.Application.EventParsers;
using IW4MAdmin.Application.Factories;
using IW4MAdmin.Application.Plugin.CSharpScript;
using IW4MAdmin.Plugins.Stats.Helpers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using Xunit;

namespace Application.Tests;

// Load the shipped scripts through the same compiler and registration path as the application.
public class ArenaParsers : IAsyncLifetime
{
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddLogging()
        .AddSingleton(new ApplicationConfiguration())
        .AddSingleton(Substitute.For<IManager>())
        .AddSingleton<IParserRegexFactory, ParserRegexFactory>()
        .AddTransient<IParserPatternMatcher, ParserPatternMatcher>()
        .AddSingleton<IGameScriptEventFactory, GameScriptEventFactory>()
        .AddSingleton<CsPluginCompiler>()
        .AddSingleton<CsPluginCommandRegistrar>()
        .BuildServiceProvider();

    public CsPluginServiceHost Host { get; private set; }

    public async Task InitializeAsync()
    {
        var watcher = ActivatorUtilities.CreateInstance<CsPluginFileWatcher>(_services);
        Host = ActivatorUtilities.CreateInstance<CsPluginServiceHost>(_services, watcher);
        await Host.StartAsync(CancellationToken.None);
        Assert.Contains(Host.LoadedRConParsers, parser => parser.Name == "BOIII Parser");
        Assert.Contains(Host.LoadedRConParsers, parser => parser.Name == "Black Ops 3 Parser");
    }

    public Task DisposeAsync()
    {
        Host.Dispose();
        return _services.DisposeAsync().AsTask();
    }
}

public class ArenaLobbyTests : IClassFixture<ArenaParsers>, IDisposable
{
    private const string Boiii = "BOIII Parser";
    private const string Retail = "Black Ops 3 Parser";
    private readonly CancellationTokenSource _stop = new();
    private readonly ServerConfiguration _config = new()
    {
        IPAddress = "127.0.0.1", Port = 27019, ManualLogPath = Path.GetFullPath("games_mp.log")
    };
    private readonly List<string> _queries = [];
    private readonly ServiceProvider _services;
    private readonly IW4MServer _server;
    private string _version = "BOIII";
    private string _running = "0";
    private string _mode = "arena";

    public ArenaLobbyTests(ArenaParsers parsers)
    {
        var settings = new ApplicationConfiguration { LatencyProbeIntervalMs = 0 };
        var manager = Substitute.For<IManager>();
        manager.CancellationToken.Returns(_stop.Token);
        manager.AdditionalRConParsers.Returns(parsers.Host.LoadedRConParsers);
        manager.AdditionalEventParsers.Returns(parsers.Host.LoadedEventParsers);
        manager.GetApplicationSettings().Configuration().Returns(settings);
        manager.GetMessageTokens().Returns([]);

        var connection = Substitute.For<IRConConnection>();
        connection.SendQueryAsync(default, default, default)
            .ReturnsForAnyArgs(call => Task.FromResult(Reply(call.Arg<string>())));
        var factory = Substitute.For<IRConConnectionFactory>();
        factory.CreateConnection(default, default, default).ReturnsForAnyArgs(connection);
        var logs = Substitute.For<IGameLogReaderFactory>();
        var reader = Substitute.For<IGameLogReader>();
        reader.UpdateInterval.Returns(1000);
        logs.CreateGameLogReader(default, default).ReturnsForAnyArgs(reader);

        _services = new ServiceCollection().AddLogging()
            .AddSingleton(manager).AddSingleton(factory).AddSingleton(logs)
            .AddSingleton(settings).AddSingleton(new DefaultSettings())
#pragma warning disable CS0612 // Server still requires the legacy logger.
            .AddSingleton(Substitute.For<SharedLibraryCore.Interfaces.ILogger>())
#pragma warning restore CS0612
            .AddSingleton(new StatManager(null, null, null, null, null))
            .BuildServiceProvider();

        _server = new IW4MServer(_config, new CommandConfiguration(), Utilities.CurrentLocalization.LocalizationIndex,
            null, _services, null, Substitute.For<ILookupCache<EFServer>>(), Substitute.For<IServerStateChecker>());
    }

    private string[] Reply(string query)
    {
        _queries.Add(query);
        if (query == "status")
        {
            return _running == "0" ? ["Map: mp_old", "Server is not running."]
                : ["Map: mp_live", "num score ping xuid name address qport"];
        }

        if (query == "sv_lobby_mode" && _mode == null)
        {
            return ["Unknown command"];
        }

        var value = query switch
        {
            "version" => _version,
            "sv_running" => _running,
            "sv_lobby_mode" => _mode,
            "mapname" => "mp_old",
            "com_maxclients" => "8",
            "sv_maxclients" => "18",
            _ => "0"
        };
        return [$"\"{query}\" is: \"{value}^7\" default: \"0^7\""];
    }

    [Theory]
    [InlineData(Boiii, false, "0", "arena", false)]
    [InlineData(Retail, true, "0", "arena", false)]
    [InlineData(Boiii, true, "2", "arena", false)]
    [InlineData(Boiii, true, "0", "mp", true)]
    [InlineData(Boiii, true, "0", null, true)]
    public async Task RejectsStoppedServerUnlessConfirmed(string parser, bool enabled, string running,
        string mode, bool shouldCheckMode)
    {
        _config.RConParserVersion = _config.EventParserVersion = parser;
        _config.AllowArenaLobby = enabled;
        _running = running;
        _mode = mode;
        var error = await Assert.ThrowsAsync<ServerException>(_server.Initialize);
        Assert.Contains("SERVER_ERROR_NOT_RUNNING", error.Message);
        Assert.Equal(shouldCheckMode, _queries.Contains("sv_lobby_mode"));
    }

    [Fact]
    public async Task ConflictingGameVersionCannotEnableArena()
    {
        _config.RConParserVersion = _config.EventParserVersion = Boiii;
        _config.AllowArenaLobby = true;
        _version = "IW4";
        await Assert.ThrowsAsync<ServerException>(_server.Initialize);
        Assert.DoesNotContain("sv_lobby_mode", _queries);
    }

    [Fact]
    public async Task LobbyAndMatchesAlternateWithoutRestart()
    {
        _config.RConParserVersion = _config.EventParserVersion = Boiii;
        _config.AllowArenaLobby = true;
        _mode = "ArEnA";
        await _server.Initialize();
        Assert.Equal("Arena Lobby", _server.CurrentMap.Name);
        Assert.Equal(8, _server.MaxClients);
        Assert.DoesNotContain("mapname", _queries);
        Assert.DoesNotContain("sv_maxclients", _queries);
        Assert.Single(_queries, q => q == "sv_running");

        foreach (var running in new[] { "0", "1", "0", "1" })
        {
            _queries.Clear();
            _running = running;
            Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
            Assert.Equal(running == "0" ? "Arena Lobby" : "mp_live", _server.CurrentMap.Name);
            Assert.Equal(["sv_running", running == "0" ? "sv_lobby_mode" : "status"], _queries);
        }
    }

    [Fact]
    public async Task StartingDuringAMatchUsesNormalServerSettings()
    {
        _config.RConParserVersion = _config.EventParserVersion = Boiii;
        _config.AllowArenaLobby = true;
        _running = "1";
        await _server.Initialize();
        Assert.Equal(18, _server.MaxClients);
        Assert.DoesNotContain("sv_lobby_mode", _queries);
        Assert.DoesNotContain("com_maxclients", _queries);
    }

    [Theory]
    [InlineData(Boiii)]
    [InlineData(Retail)]
    public async Task NormalPollingDoesNotProbeTheLobby(string parser)
    {
        Assert.False(_config.AllowArenaLobby);
        _config.RConParserVersion = _config.EventParserVersion = parser;
        _config.AllowArenaLobby = parser == Retail;
        _running = "1";
        await _server.Initialize();
        Assert.Equal(18, _server.MaxClients);
        _queries.Clear();
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Equal(["status"], _queries);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _server.Dispose();
        _stop.Dispose();
        _services.Dispose();
    }
}
