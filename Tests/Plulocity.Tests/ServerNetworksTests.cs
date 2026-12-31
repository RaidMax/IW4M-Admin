using System.Reflection;
using IW4MAdmin.Application.Misc;
using IW4MAdmin.Application.Plugin.CSharpScript;
using IW4MAdmin.Application.RConParsers;
using IW4MAdmin.Plugins.Plulocity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using Xunit;
using static Plulocity.Tests.PlulocityTests;

namespace Plulocity.Tests;

/// <summary>What other plugins see of networks, whoever provides them.</summary>
[Collection("Shares the global translations and events")]
public class ServerNetworksTests : IDisposable
{
    private readonly Proxy _proxy;
    private readonly IW4MAdmin.IW4MServer _view;
    private readonly NetworkService _service = new(NullLogger<NetworkService>.Instance, new DefaultSettings());
    private readonly IServerNetworks _networks;
    private string[] _on = ["alpha", "alpha"];
    private string _moves = "";

    public ServerNetworksTests()
    {
        _proxy = new Proxy(command => command == "plulocity" ? [List()] : ["{\"ok\":true}\n"]);
        _view = Server(_proxy);
        _view.EventParser = DispatchProxy.Create<IEventParser, GroupTests.Parser>();
        var settings = new ApplicationConfiguration();
        var provider = new NetworkGroups(NullLogger<NetworkGroups>.Instance, new PlulocityConfiguration(), null!, _service, settings,
            new ManagedServers(NullLogger<ManagedServers>.Instance, settings, TimeProvider.System), TimeProvider.System);
        _networks = new ServerNetworks([new Broken(), provider], NullLogger<ServerNetworks>.Instance);
    }

    public void Dispose() => _proxy.Dispose();

    private string List() => string.Join("\n", new[] { "alpha", "bravo" }.Select(name =>
    {
        var slots = _on.Select((server, slot) => (server, slot)).Where(item => item.server == name).Select(item => item.slot).ToList();
        return $$"""{"server":"{{name}}","map":"mp_raid","slots":18,"online":true,"open":true,"players":[{{string.Join(',', slots)}}],"ids":[{{string.Join(',', slots.Select(slot => $"\"{100 + slot}\""))}}]}""";
    }).Prepend("""{"plulocity":1,"name":"Net","can":["move","say","id","where"],"servers":2}""").Append(_moves)) + "\n";

    private Task Poll() => _service.OnStatusReceived(new ServerStatusReceiveEvent
        { Server = _view, Response = new StatusResponse { RawResponse = ["plulocity: 1"] } }, CancellationToken.None);

    private EFClient Join(int slot, long id)
    {
        var client = new EFClient
        {
            ClientId = (int)id, NetworkId = id, ClientNumber = slot, CurrentServer = _view, GameName = _view.GameCode,
            CurrentAlias = new Data.Models.EFAlias { Name = "P" + id, IPAddress = 16909060 }
        };
        _view.Clients.Add(client);
        return client;
    }

    private List<ClientMoveEvent> Moves => ((Manager)(object)_view.Manager).Events.OfType<ClientMoveEvent>().ToList();

    [Fact]
    public async Task Without_providers_there_is_nothing_and_nothing_fails()
    {
        var none = new ServerNetworks([], NullLogger<ServerNetworks>.Instance);
        var client = Join(0, 100);
        var server = new ServerNetworkMember { ServerNetworkId = "x", Name = "alpha" };
        Assert.Empty(none.GetAll());
        Assert.Null(none.Find(_view));
        Assert.Null(none.Locate(client));
        Assert.Equal(new ServerNetworkResult(false), await none.MoveAsync(client, server));
        Assert.Equal(new ServerNetworkResult(false), await none.SayAsync(server, "hello"));
        Assert.Null(await none.DetectMoveAsync(client, CancellationToken.None));
        Assert.False(await none.IsMovingAwayAsync(client, CancellationToken.None));
    }

    [Fact]
    public async Task A_network_monitored_as_one_server_can_be_used_beside_a_broken_provider()
    {
        await Poll();
        var client = Join(0, 100);
        var network = Assert.Single(_networks.GetAll());
        Assert.Same(_view, network.Monitored);
        Assert.Equal(network.Id, _networks.Find(_view)!.Id);
        Assert.All(network.Servers, server => Assert.Null(server.Monitored));
        Assert.Equal(("alpha", 2), (_networks.Locate(client)!.Name, _networks.Locate(client)!.ClientCount));

        Assert.True((await _networks.MoveAsync(client, network.Servers[1])).Success);
        Assert.Equal("plulocity move 0 bravo", _proxy.Received.Last());
        Assert.True((await _networks.SayAsync(network.Servers[1], "hello")).Success);
        Assert.False((await _networks.MoveAsync(client, network.Servers[1] with { Name = "nowhere" })).Success);
        Assert.False((await _networks.SayAsync(new ServerNetworkMember { ServerNetworkId = "broken", Name = "x" }, "hello")).Success);
    }

    [Fact]
    public async Task A_move_behind_one_server_is_told_once()
    {
        var client = Join(0, 100);
        Join(1, 101);
        await Poll();
        Assert.Empty(Moves);

        await _networks.MoveAsync(client, _networks.GetAll()[0].Servers[1]);
        _on = ["bravo", "alpha"];
        await Poll();
        await Poll();
        var move = Assert.Single(Moves);
        Assert.Same(client, move.Client);
        Assert.Equal(("alpha", "bravo", false), (move.Move.From.Name, move.Move.To.Name, move.Move.IsRescue));

        _on = ["alpha", "alpha"];
        _moves = """{"moves":[{"id":"100","from":"bravo","to":"alpha","seconds":1,"rescued":true}]}""";
        await Poll();
        Assert.True(Moves[1].Move.IsRescue);
        Assert.Equal(2, Moves.Count);
    }

    [Fact]
    public async Task Someone_else_in_the_slot_has_not_moved()
    {
        Join(0, 999); // the proxy has 100 there
        await Poll();
        _on = ["bravo", "alpha"];
        await Poll();
        Assert.Empty(Moves);

        _view.Clients.Clear();
        Join(0, 100); // new, so there is nowhere they moved from
        await Poll();
        Assert.Empty(Moves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_join_goes_on_if_a_provider_fails_or_never_answers(bool fails)
    {
        var networks = new ServerNetworks([new Broken { Hangs = !fails }], NullLogger<ServerNetworks>.Instance);
        GroupTests.SetProxiedPlayers(_view, networks);
        var client = Join(0, 100);
        GroupTests.OnProxiedPlayers<object?>(_view, "Expect", client);
        Assert.Equal((true, null), await GroupTests.OnProxiedPlayers<Task<(bool, ClientMove?)>>(_view, "TakeOverAsync", client).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await networks.IsMovingAwayAsync(client).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Script_plugins_can_use_it()
    {
        const string script = """
            using System.Collections.Generic; using System.Linq; using System.Threading.Tasks;
            using SharedLibraryCore.Interfaces; using SharedLibraryCore.Interfaces.Events;
            public class Script
            {
                public readonly List<string> Seen = [];
                public Script(IServerNetworks networks)
                {
                    Seen.Add(networks.GetAll().Single().Servers[1].Name);
                    IManagementEventSubscriptions.ClientMoved += (moved, _) =>
                    {
                        Seen.Add($"{moved.Client.Name} {moved.Move.From.Name} {moved.Move.To.Name}");
                        return Task.CompletedTask;
                    };
                }
            }
            """;
        Join(0, 100);
        await Poll();
        var type = new CsPluginCompiler(NullLogger<CsPluginCompiler>.Instance)
            .CompileFromSource(script, "Script.cs", new CsPluginLoadContext()).GetType("Script")!;
        var plugin = Activator.CreateInstance(type, _networks)!;
        _on = ["bravo", "alpha"];
        await Poll();
        await IManagementEventSubscriptions.InvokeEventAsync(Moves.Single(), CancellationToken.None);
        Assert.Equal(["bravo", "P100 alpha bravo"], (List<string>)type.GetField("Seen")!.GetValue(plugin)!);

        var fromJs = new IW4MAdmin.Application.Plugin.Script.ScriptPluginServiceResolver(
            new ServiceCollection().AddSingleton(_networks).BuildServiceProvider()).ResolveService("IServerNetworks");
        Assert.Same(_networks, fromJs);
    }

    private class Broken : IServerNetworkProvider
    {
        public bool Hangs { get; init; }
        public IReadOnlyList<ServerNetwork> GetNetworks() => throw new InvalidOperationException();
        public ServerNetworkMember Locate(EFClient client) => throw new InvalidOperationException();
        public Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token) =>
            Hangs ? new TaskCompletionSource<ClientMove?>().Task : throw new InvalidOperationException();
        public Task<bool> IsMovingAwayAsync(EFClient client, CancellationToken token) =>
            Hangs ? new TaskCompletionSource<bool>().Task : throw new InvalidOperationException();
        public Task<ServerNetworkResult> MoveAsync(EFClient client, ServerNetworkMember destination, CancellationToken token) => throw new InvalidOperationException();
        public Task<ServerNetworkResult> SayAsync(ServerNetworkMember server, string message, CancellationToken token) => throw new InvalidOperationException();
    }
}
