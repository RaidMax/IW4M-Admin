using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Data.Models.Server;
using IW4MAdmin.Plugins.Plulocity;
using IW4MAdmin.Plugins.Plulocity.Commands;
using IW4MAdmin.Application.RConParsers;
using IW4MAdmin.Application.Factories;
using Integrations.Cod;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using Xunit;

namespace Plulocity.Tests;

/// <summary>A Plulocity network, which passes for one server and tells of those behind it.</summary>
[Collection("Shares the global translations and events")]
public class PlulocityTests
{
    private readonly NetworkService _networks = new(NullLogger<NetworkService>.Instance, new DefaultSettings());
    private const string Network = """{"plulocity":1,"name":"NukeJacked","game":"t6mp","can":["move","say","dance"],"servers":2,"new":{}}""";
    private const string Hub = """{"server":"hub","map":"mp_nuketown_2020","mode":"tdm","slots":18,"online":true,"open":true,"default":true,"players":[0,3]}""";
    private const string Bravo = """{"server":"bravo","map":"","mode":"","slots":12,"online":false,"open":false,"default":false,"players":[]}""";

    [Theory]
    [InlineData("plulocity: 1", true)]
    [InlineData("plulocity: 2", true)]
    [InlineData("map: network", false)]
    [InlineData("  1   500   48 870776 plulocity: 1 0 10.0.0.1:28960 123 25000", false)]
    public void Only_a_line_of_its_own_in_status_makes_a_network(string line, bool isNetwork) =>
        Assert.Equal(isNetwork, PlulocityProtocol.IsNetwork(["map: network", line, "num score ping guid name"]));

    [Fact]
    public void Status_without_a_reply_is_not_a_network() => Assert.False(PlulocityProtocol.IsNetwork(null));

    [Fact]
    public void Reads_the_servers_and_ignores_what_it_does_not_know()
    {
        var network = PlulocityProtocol.ReadNetwork([Network, """{"weather":"rain"}""", "hello", Bravo, Hub])!;

        Assert.Equal(("NukeJacked", true, true), (network.Name, network.CanMove, network.CanMessage));
        Assert.Equal(["bravo", "hub"], network.Servers.Select(server => server.Name));
        Assert.Equal("hub", network.ServerOf(3)!.Name);
        Assert.Null(network.ServerOf(1));
        var bravo = network.FindServer("bravo")!;
        Assert.Equal((false, false, false, 12), (bravo.IsOnline, bravo.IsOpen, bravo.IsDefault, bravo.MaxClients));
    }

    [Fact]
    public void Offers_only_what_the_network_can_do()
    {
        var network = PlulocityProtocol.ReadNetwork(["""{"plulocity":1,"name":"N"}""", Hub])!;
        Assert.False(network.CanMove);
        Assert.False(network.CanMessage);
    }

    public static TheoryData<string[]> Incomplete => new()
    {
        new[] { Network, Hub }, new[] { Hub, Bravo }, new[] { Network, Hub, Bravo[..40] }, Array.Empty<string>(),
        new[] { Network, Hub, """{"server":"x","slots":"many"}""" }
    };

    [Theory, MemberData(nameof(Incomplete))]
    public void An_incomplete_reply_is_no_reply(string[] lines) => Assert.Null(PlulocityProtocol.ReadNetwork(lines));

    [Fact]
    public void Reads_results()
    {
        Assert.True(PlulocityProtocol.ReadResult(["""{"ok":true}"""]).Success);
        Assert.Equal(new ServerNetworkResult(false, "bravo: server is full"),
            PlulocityProtocol.ReadResult(["""{"ok":false,"reason":"bravo: server is full"}"""]));
        Assert.False(PlulocityProtocol.ReadResult([]).Success);
        Assert.False(PlulocityProtocol.ReadResult(["Unknown command"]).Success);
    }

    [Theory]
    [InlineData("HUB", "hub")]
    [InlineData("nuke1", "nuke1")]
    [InlineData("nuke10", "nuke10")]
    [InlineData("h", "hub")]
    [InlineData("nuke", null)]
    [InlineData("", null)]
    public void Finds_a_server_by_name_or_a_clear_start_of_it(string name, string? found)
    {
        var network = new GameNetwork("N", true, true, new[] { "hub", "nuke1", "nuke10" }
            .Select(server => new GameNetworkServer(server, "", "", 1, true, true, false, [], "", [])).ToList());
        Assert.Equal(found, network.FindServer(name)?.Name);
    }

    // ---- over RCON, with a parser that by default does not wait for replies, as for Black Ops II ----

    [Fact]
    public async Task The_servers_are_refreshed_and_kept_when_that_fails()
    {
        using var proxy = new Proxy(_ => [$"{Network}\n{Hub}\n", $"{Bravo}\n"]);
        var server = Server(proxy);

        await Refresh(server, isNetwork: true);
        Assert.Equal(2, Known(server)!.Servers.Count);

        proxy.Answer = _ => [$"{Network}\n{Hub}\n"]; // the second packet got lost
        var known = Known(server);
        await Refresh(server, isNetwork: true);
        Assert.Same(known, Known(server));

        // the mark can get lost with its packet too
        await Refresh(server, isNetwork: false);
        await Refresh(server, isNetwork: false);
        Assert.Same(known, Known(server));
        await Refresh(server, isNetwork: true);
        await Refresh(server, isNetwork: false);
        await Refresh(server, isNetwork: false);
        Assert.Same(known, Known(server));
        await Refresh(server, isNetwork: false);
        Assert.Null(Known(server));
        Assert.Null(server.StatusText);
    }

    [Theory]
    [InlineData("hub:1 bravo:1", "2 servers")]
    [InlineData("hub:1 bravo:0", "1 of 2 servers online")]
    [InlineData("hub:1", "mp_raid \u2022 tdm")]
    [InlineData("hub:0", "0 of 1 servers online")]
    [InlineData("", null)]
    public async Task Says_how_many_servers_there_are_in_place_of_the_map(string servers, string? shown)
    {
        Utilities.CurrentLocalization = new SharedLibraryCore.Localization.Layout(new Dictionary<string, string>
        {
            ["WEBFRONT_PLULOCITY_SERVERS"] = "{{count}} servers",
            ["WEBFRONT_PLULOCITY_SERVERS_ONLINE"] = "{{online}} of {{count}} servers online"
        });
        var lines = servers.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split(':')).Select(item =>
            $$"""{"server":"{{item[0]}}","map":"mp_raid","mode":"tdm","online":{{(item[1] == "1" ? "true" : "false")}}}""");
        using var proxy = new Proxy(_ => [string.Join('\n', lines.Prepend("""{"plulocity":1,"name":"N"}""")) + "\n"]);
        var server = Server(proxy);

        await Refresh(server, isNetwork: true);

        Assert.Equal(shown, server.StatusText);
    }

    /// <summary>The whole way: IW4MAdmin polls status, says so to plugins, and the servers are asked for.</summary>
    [Theory]
    [InlineData("ÿÿÿÿprint\n", "print\n")]
    [InlineData("ÿÿÿÿ(\u0001|print) ?", "print ")]
    public async Task Polling_status_finds_the_network(string header, string sent)
    {
        const string columns = "num score ping guid   name            lastmsg address               qport rate\n";
        using var proxy = new Proxy(command => command == "status"
            ? [$"map: network\nplulocity: 1\n{columns}", "--- ----- ----\n\n"]
            : [$"{Network}\n{Hub}\n{Bravo}\n"]) { Header = sent };
        var server = Server(proxy, header);

        Assert.NotNull(await Utilities.GetStatusAsync(server, CancellationToken.None));
        var status = Assert.Single(((Manager)(object)server.Manager).Events.OfType<ServerStatusReceiveEvent>());
        await _networks.OnStatusReceived(status, CancellationToken.None);

        Assert.Equal(["hub", "bravo"], Known(server)!.Servers.Select(item => item.Name));
        Assert.Equal(["status", "plulocity"], proxy.Received);
    }

    [Fact]
    public async Task An_ordinary_server_is_sent_nothing_extra()
    {
        using var proxy = new Proxy(_ => []);
        await Refresh(Server(proxy), isNetwork: false);
        Assert.Empty(proxy.Received);
    }

    [Theory]
    [InlineData(",\"port\":29850", 29850, null)]
    [InlineData(",\"port\":29850,\"address\":\"203.0.113.5\"", 29850, "203.0.113.5")]
    [InlineData(",\"port\":29850,\"address\":\"172.16.0.1\"", 29850, null)]
    [InlineData(",\"port\":29850,\"address\":\"0.0.0.0\"", 29850, null)]
    [InlineData(",\"port\":0", null, null)]
    [InlineData("", null, null)]
    public async Task Players_connect_where_the_network_says(string where, int? port, string? address)
    {
        using var proxy = new Proxy(_ => [$$"""{"plulocity":1,"name":"N"{{where}}}""" + "\n" + Hub + "\n"]);
        var server = InNetworks(Server(proxy));
        Assert.Equal(proxy.Address.Port, server.JoinPort);

        await Refresh(server, isNetwork: true);

        Assert.Equal(port, server.JoinPort);
        Assert.Equal(address, server.JoinAddress!.Address);

        for (var i = 0; i < 3; i++) await Refresh(server, isNetwork: false);
        Assert.Null(server.JoinAddress);
        Assert.Equal(proxy.Address.Port, server.JoinPort);
    }

    [Fact]
    public async Task A_network_that_never_answered_offers_no_port_until_it_is_an_ordinary_server_again()
    {
        using var proxy = new Proxy(_ => ["nonsense\n"]);
        var server = InNetworks(Server(proxy));
        await Refresh(server, isNetwork: true);
        Assert.Null(server.JoinPort);
        for (var i = 0; i < 3; i++) await Refresh(server, isNetwork: false);
        Assert.Equal(proxy.Address.Port, server.JoinPort);
    }

    /// <summary>Has a server ask these networks where players connect.</summary>
    private Server InNetworks(Server server)
    {
        var settings = new ApplicationConfiguration();
        var groups = new NetworkGroups(NullLogger<NetworkGroups>.Instance, new PlulocityConfiguration(), null!, _networks, settings,
            new ManagedServers(NullLogger<ManagedServers>.Instance, settings, TimeProvider.System), TimeProvider.System);
        GroupTests.SetNetworks(server, () => [groups]);
        return server;
    }

    /// <summary>What a click on a server of the network shows.</summary>
    [Fact]
    public async Task Choosing_a_server_shows_its_players_as_they_move()
    {
        using var proxy = new Proxy(command => command == "plulocity" ? [$"{Network}\n{Hub}\n{Bravo}\n"] : ["{\"ok\":true}\n"]);
        var server = Server(proxy);
        await Refresh(server, isNetwork: true);
        for (var slot = 0; slot < 4; slot += 3)
            server.Clients.Add(new EFClient { ClientId = slot + 1, NetworkId = slot + 1, ClientNumber = slot, CurrentServer = server });
        var renders = 0;
        var players = new WebCommon.Services.PlayerFilter(() => renders++);
        Assert.True(players.Includes(1));

        players.Select("hub", id => _networks.ServerOf(server.Id, id)?.Name == "hub");
        Assert.True(players.Includes(1) && players.Includes(4));
        await _networks.MoveAsync(_networks.Find(server.Id)!, server.Clients[1], Known(server)!.FindServer("bravo")!, CancellationToken.None);
        Assert.True(players.Includes(1));
        Assert.False(players.Includes(4));

        players.Clear();
        players.Clear();
        Assert.True(players.Includes(4));
        Assert.Equal(2, renders);
    }

    [Fact]
    public async Task A_slow_move_is_sent_once_and_shows_at_once()
    {
        using var proxy = new Proxy(_ => [$"{Network}\n{Hub}\n{Bravo}\n"]);
        var server = Server(proxy);
        await Refresh(server, isNetwork: true);
        proxy.Received.Clear();
        proxy.Answer = _ => { Thread.Sleep(2000); return ["{\"ok\":true}\n"]; };

        var result = await _networks.MoveAsync(_networks.Find(server.Id)!, new EFClient { ClientNumber = 3 }, Known(server)!.FindServer("bravo")!, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("plulocity move 3 bravo", Assert.Single(proxy.Received));
        Assert.Equal("bravo", Known(server)!.ServerOf(3)!.Name);
        Assert.Equal("hub", Known(server)!.ServerOf(0)!.Name);
    }

    [Fact]
    public async Task Boiii_replies_in_several_packets_are_put_together()
    {
        using var proxy = new Proxy(_ => [$"{Network}\n{Hub}\n", $"{Bravo}\n"]) { Header = "print " };
        var server = Server(proxy, "ÿÿÿÿ(\u0001|print) ?");
        await Refresh(server, isNetwork: true);
        Assert.Equal(2, Known(server)!.Servers.Count);
    }

    // ---- commands ----

    [Theory]
    [InlineData("bravo", "{\"ok\":true}", false, "PLUGINS_PLULOCITY_MOVE_SUCCESS")]
    [InlineData("bravo", "{\"ok\":false,\"reason\":\"bravo: server is full\"}", true, "PLUGINS_PLULOCITY_MOVE_FAIL: bravo: server is full")]
    [InlineData("nowhere", "{\"ok\":true}", true, "PLUGINS_PLULOCITY_UNKNOWN_SERVER")]
    public async Task Moving_a_player_says_what_came_of_it(string to, string answer, bool failed, string told)
    {
        using var proxy = new Proxy(_ => [$"{Network}\n{Hub}\n{Bravo}\n"]);
        var server = Server(proxy);
        await Refresh(server, isNetwork: true);
        proxy.Answer = _ => [answer + "\n"];
        var player = new EFClient { ClientId = 7, NetworkId = 70, ClientNumber = 3, CurrentServer = server };
        server.Clients.Add(player);

        var run = await Run(new MovePlayerCommand(new CommandConfiguration(), Keys(), _networks), server, to, player);

        Assert.Equal(failed, run.Failed);
        Assert.Equal(told, Assert.Single(run.Output));
    }

    [Fact]
    public async Task A_message_goes_to_one_server_as_written()
    {
        using var proxy = new Proxy(_ => [$"{Network}\n{Hub}\n{Bravo}\n"]);
        var server = Server(proxy);
        await Refresh(server, isNetwork: true);
        proxy.Received.Clear();
        proxy.Answer = _ => ["{\"ok\":true}\n"];

        var run = await Run(new SayServerCommand(new CommandConfiguration(), Keys(), _networks), server, "hub hello there", null);

        Assert.False(run.Failed);
        Assert.StartsWith("plulocity say hub ", Assert.Single(proxy.Received));
    }

    [Fact]
    public async Task Commands_say_so_on_an_ordinary_server()
    {
        using var proxy = new Proxy(_ => []);
        var run = await Run(new SayServerCommand(new CommandConfiguration(), Keys(), _networks), Server(proxy), "hub hello", null);
        Assert.True(run.Failed);
        Assert.Equal("PLUGINS_PLULOCITY_UNAVAILABLE", Assert.Single(run.Output));
        Assert.Empty(proxy.Received);
    }

    private static async Task<GameEvent> Run(Command command, Server server, string data, EFClient? target)
    {
        var run = new GameEvent
        {
            Type = GameEvent.EventType.Command, Owner = server, Data = data, Target = target, IsRemote = true,
            CorrelationId = Guid.NewGuid(), Origin = new EFClient { ClientId = 1, CurrentServer = server }
        };
        // replies go to the webfront by way of the event they belong to
        var manager = (Manager)(object)server.Manager;
        manager.Told = run.Output;
        await command.ExecuteAsync(run);
        return run;
    }

    private static ITranslationLookup Keys() => DispatchProxy.Create<ITranslationLookup, KeyLookup>();

    private GameNetwork? Known(Server server) => _networks.Find(server.Id)?.Network;

    private Task Refresh(Server server, bool isNetwork) => _networks.OnStatusReceived(new ServerStatusReceiveEvent
    {
        Server = server,
        Response = new StatusResponse { RawResponse = isNetwork ? ["map: network", "plulocity: 1"] : ["map: network"] }
    }, CancellationToken.None);

    internal static IW4MAdmin.IW4MServer Server(Proxy proxy, string header = "ÿÿÿÿprint\n")
    {
        var services = new ServiceCollection()
            .AddTransient<IParserPatternMatcher, IW4MAdmin.Application.EventParsers.ParserPatternMatcher>().BuildServiceProvider();
        var parser = new BaseRConParser(NullLogger<BaseRConParser>.Instance, new ParserRegexFactory(services))
            { GameName = SharedLibraryCore.Server.Game.T6 };
        parser.Configuration.WaitForResponse = false;
        parser.Configuration.FloodProtectInterval = 0;
        parser.Configuration.CommandPrefixes.RConResponse = header;

        var connection = new CodRConConnection(proxy.Address, "secret", NullLogger<CodRConConnection>.Instance, Encoding.Latin1, 3);
        connection.SetConfiguration(parser);

        var server = Check.Server(new EFServer { ServerId = 1, Port = proxy.Address.Port });
        typeof(Server).GetProperty("RemoteConnection")!.SetValue(server, connection);
        server.RconParser = parser;
        typeof(Server).GetProperty("Maps")!.SetValue(server, new List<Map>());
        typeof(Server).GetProperty("Manager")!.SetValue(server, DispatchProxy.Create<IManager, Manager>());
        return server;
    }

    /// <summary>Answers RCON as the proxy does, and remembers what it was asked.</summary>
    internal sealed class Proxy : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        public Func<string, string[]> Answer { get; set; }
        public string Header { get; init; } = "print\n";
        public List<string> Received { get; } = [];
        public IPEndPoint Address => (IPEndPoint)_udp.Client.LocalEndPoint!;

        public Proxy(Func<string, string[]> answer)
        {
            Answer = answer;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var request = await _udp.ReceiveAsync();
                    var command = Encoding.Latin1.GetString(request.Buffer).TrimEnd('\0').Split(' ', 3)[2];
                    Received.Add(command);
                    foreach (var packet in Answer(command))
                        await _udp.SendAsync(Encoding.Latin1.GetBytes("ÿÿÿÿ" + Header + packet), request.RemoteEndPoint);
                }
            });
        }

        public void Dispose() => _udp.Dispose();
    }

    public class Manager : DispatchProxy
    {
        public List<string>? Told { get; set; }
        public List<object> Events { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IManager.AddEvent) && args![0] is GameEvent { Type: GameEvent.EventType.Tell } tell)
                Told?.Add(tell.Data);
            if (method.Name == nameof(IManager.QueueEvent)) Events.Add(args![0]!);
            if (method.Name == nameof(IManager.GetServers)) return new List<Server>();
            if (method.Name == "get_ProcessingEvents") return Activator.CreateInstance(typeof(System.Collections.Concurrent.ConcurrentDictionary<,>).MakeGenericType(method.ReturnType.GetGenericArguments()));
            return method.ReturnType == typeof(CancellationToken) ? CancellationToken.None : null;
        }
    }

    public class KeyLookup : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(string) ? args![0] : null;
    }
}
