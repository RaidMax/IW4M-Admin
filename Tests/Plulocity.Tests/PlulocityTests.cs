using System.Net;
using System.Reflection;
using Data.Models.Server;
using IW4MAdmin.Application.Misc;
using IW4MAdmin.Plugins.Plulocity.Commands;
using IW4MAdmin.Plugins.Plulocity.Configuration;
using IW4MAdmin.Plugins.Plulocity.Link;
using IW4MAdmin.Plugins.Plulocity.Models;
using IW4MAdmin.Plugins.Plulocity.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Interfaces;
using Xunit;

namespace Plulocity.Tests;

/// <summary>What people see of a network and can do with it.</summary>
[Collection("Shares the global translations and events")]
public class PlulocityTests : IDisposable
{
    private readonly FakeNetwork _proxy = new(("hub", 1001), ("bravo", 1002));
    private readonly TestNetwork _test;

    public PlulocityTests()
    {
        Utilities.CurrentLocalization = new SharedLibraryCore.Localization.Layout(new Dictionary<string, string>
        {
            ["WEBFRONT_PLULOCITY_SERVERS"] = "{{count}} servers",
            ["WEBFRONT_PLULOCITY_SERVERS_ONLINE"] = "{{online}} of {{count}} servers online"
        });
        Utilities.DefaultLogger ??= NullLogger.Instance;
        _test = new TestNetwork(_proxy);
    }

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData("HUB", "hub")]
    [InlineData("nuke1", "nuke1")]
    [InlineData("nuke10", "nuke10")]
    [InlineData("h", "hub")]
    [InlineData("nuke", null)]
    [InlineData("", null)]
    public void Finds_a_server_by_name_or_a_clear_start_of_it(string name, string? found)
    {
        var network = new GameNetwork("N", true, new[] { "hub", "nuke1", "nuke10" }
            .Select(server => new GameNetworkServer(server, "", "", 1, true, true, false, "")).ToList());
        Assert.Equal(found, network.FindServer(name)?.Name);
    }

    [Theory]
    [InlineData(2, 2, "2 servers")]
    [InlineData(2, 1, "1 of 2 servers online")]
    [InlineData(1, 1, "mp_raid \u2022 tdm")]
    [InlineData(1, 0, "0 of 1 servers online")]
    public void Says_how_many_servers_there_are_in_place_of_the_map(int count, int online, string shown)
    {
        var servers = Enumerable.Range(0, count).Select(i => new GameNetworkServer($"s{i}", "mp_raid", "tdm", 18, i < online, true, i == 0, "")).ToList();
        Assert.Equal(shown, _test.Networks.Summarize(TestNetwork.Server("x", 1, _test.Manager), new GameNetwork("N", true, servers)));
    }

    [Theory]
    [InlineData("0.0.0.0:29850", 29850, null)]
    [InlineData("203.0.113.5:29850", 29850, "203.0.113.5")]
    [InlineData("172.16.0.1:29850", 29850, null)]
    [InlineData("", null, null)]
    public async Task Players_connect_where_the_network_says(string where, int? port, string? address)
    {
        _proxy.Address = where;
        await _test.StartAsync();
        var server = _test.Servers[0];
        Assert.Equal(port, server.JoinPort);
        Assert.Equal(address, server.JoinAddress!.Address);

        // no longer grouped, but still behind the proxy
        _test.Networks.RemoveGroup(Assert.Single(_test.Networks.All).Id);
        Assert.Null(server.JoinPort);
    }

    /// <summary>What a click on a server of the network shows.</summary>
    [Fact]
    public async Task Choosing_a_server_shows_its_players_as_they_move()
    {
        await _test.StartAsync();
        var (hub, bravo) = (_test.Servers[0], _test.Servers[1]);
        for (var id = 1; id <= 4; id += 3) hub.Clients.Add(new EFClient { ClientId = id, NetworkId = id, ClientNumber = id, CurrentServer = hub });
        var renders = 0;
        var players = new WebCommon.Services.PlayerFilter(() => renders++);
        Assert.True(players.Includes(1));

        var known = Assert.Single(_test.Networks.All);
        players.Select("hub", id => _test.Networks.ServerOf(known.Id, id)?.Name == "hub");
        Assert.True(players.Includes(1) && players.Includes(4));
        // on both for a moment, while they move
        bravo.Clients.Add(new EFClient { ClientId = 4, NetworkId = 4, ClientNumber = 0, CurrentServer = bravo, ConnectionTime = DateTime.UtcNow.AddSeconds(5) });
        Assert.True(players.Includes(1));
        Assert.False(players.Includes(4));

        players.Clear();
        players.Clear();
        Assert.True(players.Includes(4));
        Assert.Equal(2, renders);
    }

    // ---- commands ----

    [Theory]
    [InlineData("bravo", null, false, "PLUGINS_PLULOCITY_MOVE_SUCCESS")]
    [InlineData("bravo", "bravo: server is full", true, "PLUGINS_PLULOCITY_MOVE_FAIL: bravo: server is full")]
    [InlineData("nowhere", null, true, "PLUGINS_PLULOCITY_UNKNOWN_SERVER")]
    public async Task Moving_a_player_says_what_came_of_it(string to, string? reason, bool failed, string told)
    {
        await _test.StartAsync();
        _proxy.Answer = _ => new Result { Outcome = reason is null ? Outcome.Done : Outcome.Failed, Reason = reason ?? "" };
        _proxy.Happen("hub", "player.joined", new PlayerJoined { Connection = 5, Id = "70", Name = "Ann" });
        await _test.ReadAsync("hub");
        var player = new EFClient { ClientId = 7, NetworkId = 70, CurrentServer = _test.Servers[0] };
        _test.Servers[0].Clients.Add(player);

        var run = await Run(new MovePlayerCommand(new CommandConfiguration(), Keys(), _test.Networks), _test.Servers[0], to, player);

        Assert.Equal(failed, run.Failed);
        Assert.Equal(told, Assert.Single(run.Output));
    }

    [Fact]
    public async Task A_message_goes_to_one_server()
    {
        await _test.StartAsync();
        var run = await Run(new SayServerCommand(new CommandConfiguration(), Keys(), _test.Networks), _test.Servers[0], "bravo hello there", null);
        Assert.False(run.Failed);
        var sent = Assert.Single(_test.Manager.GameEvents, item => item.Type == GameEvent.EventType.Broadcast);
        Assert.Equal(_test.Servers[1], sent.Owner);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commands_say_so_where_they_cannot_work(bool watchesOnly)
    {
        if (watchesOnly)
        {
            _proxy.Role = "read";
            await _test.StartAsync();
        }

        var run = await Run(new SayServerCommand(new CommandConfiguration(), Keys(), _test.Networks),
            watchesOnly ? _test.Servers[0] : TestNetwork.Server("ordinary", 7, _test.Manager), "hub hello", null);
        Assert.True(run.Failed);
        Assert.Equal("PLUGINS_PLULOCITY_UNAVAILABLE", Assert.Single(run.Output));
    }

    private static async Task<GameEvent> Run(Command command, Server server, string data, EFClient? target)
    {
        var run = new GameEvent
        {
            Type = GameEvent.EventType.Command, Owner = server, Data = data, Target = target, IsRemote = true,
            CorrelationId = Guid.NewGuid(), Origin = new EFClient { ClientId = 1, CurrentServer = server }
        };
        // replies go to the webfront by way of the event they belong to
        ((GroupTests.FakeManager)(object)server.Manager).Told = run.Output;
        await command.ExecuteAsync(run);
        return run;
    }

    private static ITranslationLookup Keys() => DispatchProxy.Create<ITranslationLookup, KeyLookup>();

    public class KeyLookup : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(string) ? args![0] : null;
    }
}
