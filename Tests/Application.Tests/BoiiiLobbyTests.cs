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
public class BoiiiLobbyParsers : IAsyncLifetime
{
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddLogging()
        .AddSingleton(new ApplicationConfiguration())
        .AddSingleton(Substitute.For<IManager>())
        .AddSingleton(Substitute.For<IPluginImporter>())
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

public class BoiiiLobbyTests : IClassFixture<BoiiiLobbyParsers>, IDisposable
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
    private string _skipLobby = "0";
    private string[] _lobbyStatus = ["Map: mp_old", "Server is not running."];

    public BoiiiLobbyTests(BoiiiLobbyParsers parsers)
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
            return _running == "0" ? _lobbyStatus
                : ["Map: mp_live", "num score ping xuid name address qport"];
        }

        if ((query == "sv_lobby_mode" && _mode == null) || (query == "sv_skip_lobby" && _skipLobby == null))
        {
            return ["Unknown command"];
        }

        var value = query switch
        {
            "version" => _version,
            "sv_running" => _running,
            "sv_lobby_mode" => _mode,
            "sv_skip_lobby" => _skipLobby,
            "mapname" => "mp_old",
            "com_maxclients" => "8",
            "sv_maxclients" => "18",
            _ => "0"
        };
        return [$"\"{query}\" is: \"{value}^7\" default: \"0^7\""];
    }

    [Theory]
    [InlineData(Retail, "0", "arena", "0", false)]
    [InlineData(Boiii, "2", "arena", "0", false)]
    [InlineData(Boiii, "0", "mp", "1", true)]
    [InlineData(Boiii, "0", "arena", "1", true)]
    [InlineData(Boiii, "0", "zm", null, true)]
    [InlineData(Boiii, "0", "unknown", "0", true)]
    [InlineData(Boiii, "0", null, "0", true)]
    public async Task RejectsStoppedServerUnlessConfirmed(string parser, string running,
        string mode, string skipLobby, bool shouldCheckMode)
    {
        _config.RConParserVersion = _config.EventParserVersion = parser;
        _running = running;
        _mode = mode;
        _skipLobby = skipLobby;
        var error = await Assert.ThrowsAsync<ServerException>(_server.Initialize);
        Assert.Contains("SERVER_ERROR_NOT_RUNNING", error.Message);
        Assert.Equal(shouldCheckMode, _queries.Contains("sv_lobby_mode"));
    }

    [Fact]
    public async Task ConflictingGameVersionCannotEnableLobby()
    {
        _config.RConParserVersion = _config.EventParserVersion = Boiii;
        _version = "IW4";
        await Assert.ThrowsAsync<ServerException>(_server.Initialize);
        Assert.DoesNotContain("sv_lobby_mode", _queries);
    }

    [Theory]
    [InlineData("ArEnA")]
    [InlineData("mp")]
    [InlineData("zm")]
    [InlineData("cp")]
    [InlineData("cpzm")]
    [InlineData("fr")]
    [InlineData("doa")]
    public async Task LobbyAndMatchesAlternateWithoutRestart(string mode)
    {
        _config.RConParserVersion = _config.EventParserVersion = Boiii;
        _mode = mode;
        await _server.Initialize();
        Assert.True(_server.IsInLobby);
        Assert.Equal("Lobby", _server.MapDisplayName);
        Assert.Empty(_server.CurrentMap.Name);
        Assert.Equal(8, _server.MaxClients);
        Assert.DoesNotContain("mapname", _queries);
        Assert.DoesNotContain("sv_maxclients", _queries);
        Assert.Single(_queries, q => q == "sv_running");

        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Empty(_server.CurrentMap.Name);
        foreach (var running in new[] { "1", "0", "1" })
        {
            _running = running;
            Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
            Assert.Equal(running == "0", _server.IsInLobby);
            Assert.Equal(running == "0" ? "Lobby" : "mp_live", _server.MapDisplayName);
            Assert.Equal("mp_live", _server.CurrentMap.Name);
        }
    }

    [Fact]
    public async Task LobbyRosterIsDisplayOnlyAndRefreshesBetweenPolls()
    {
        _config.RConParserVersion = _config.EventParserVersion = Boiii;
        await _server.Initialize();
        _lobbyStatus = ["Map: mp_apartments", "Gametype: sd", "---------- Lobby Info ----------",
            "We are hosting a lobby with 1 members:", "     0: Player One ", "---------- Server ----------",
            "Server is not running."];
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Equal(["Player One"], _server.LobbyMembers);
        Assert.Equal(1, _server.DisplayClientCount);
        Assert.Empty(_server.GetClientsAsList());
        Assert.Empty(_server.CurrentMap.Name);
        _lobbyStatus = ["We are hosting a lobby with 2 members:", " 0: A:B", " 4: ^5Two", "5: extra"];
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Equal(["A:B", "^5Two"], _server.LobbyMembers);
        _lobbyStatus = ["We are hosting a lobby with 0 members:", " 0: old"];
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Empty(_server.LobbyMembers);
        _lobbyStatus = ["We are hosting a lobby with 1 member:", " 0: New"];
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Equal(["New"], _server.LobbyMembers);
        _running = "1";
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.False(_server.IsInLobby);
        Assert.Empty(_server.LobbyMembers);
        _running = "0";
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Equal(["New"], _server.LobbyMembers);
        _lobbyStatus = ["Map: mp_old", "0: unrelated", "Server is not running."];
        Assert.True(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.Empty(_server.LobbyMembers);
    }

    [Fact]
    public async Task MissingPlayerTableDoesNotHideAStoppedServer()
    {
        _config.RConParserVersion = _config.EventParserVersion = Boiii;
        _running = "1";
        _mode = "mp";
        _skipLobby = "1";
        await _server.Initialize();

        _running = "0";
        Assert.False(await _server.ProcessUpdatesAsync(_stop.Token));
        Assert.False(_server.IsInLobby);
    }

    [Theory]
    [InlineData(Boiii)]
    [InlineData(Retail)]
    public async Task ActiveServersUseNormalSettingsAndPollOnlyStatus(string parser)
    {
        _config.RConParserVersion = _config.EventParserVersion = parser;
        _running = "1";
        await _server.Initialize();
        Assert.False(_server.IsInLobby);
        Assert.Equal(18, _server.MaxClients);
        Assert.DoesNotContain("sv_lobby_mode", _queries);
        Assert.DoesNotContain("com_maxclients", _queries);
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
