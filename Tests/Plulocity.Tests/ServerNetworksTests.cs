using System.Reflection;
using IW4MAdmin.Application.Misc;
using IW4MAdmin.Application.Plugin.CSharpScript;
using IW4MAdmin.Plugins.Plulocity.Link;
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

namespace Plulocity.Tests;

/// <summary>What other plugins see of networks, whoever provides them.</summary>
[Collection("Shares the global translations and events")]
public class ServerNetworksTests : IDisposable
{
    private readonly FakeNetwork _proxy = new(("alpha", 1001), ("bravo", 1002));
    private readonly TestNetwork _test;
    private readonly IServerNetworks _networks;
    private Server Alpha => _test.Servers[0];

    public ServerNetworksTests()
    {
        Utilities.CurrentLocalization = new SharedLibraryCore.Localization.Layout(new Dictionary<string, string> { ["WEBFRONT_PLULOCITY_SERVERS"] = "{{count}} servers" });
        Utilities.DefaultLogger ??= NullLogger.Instance;
        _test = new TestNetwork(_proxy);
        _networks = new ServerNetworks([new Broken(), _test.Groups], NullLogger<ServerNetworks>.Instance);
    }

    public void Dispose() => _test.Dispose();

    private EFClient Join(int slot, long id)
    {
        var client = new EFClient
        {
            ClientId = (int)id, NetworkId = id, ClientNumber = slot, CurrentServer = Alpha, GameName = Alpha.GameCode,
            CurrentAlias = new Data.Models.EFAlias { Name = "P" + id, IPAddress = 16909060 }
        };
        Alpha.Clients.Add(client);
        return client;
    }

    [Fact]
    public async Task Without_providers_there_is_nothing_and_nothing_fails()
    {
        var none = new ServerNetworks([], NullLogger<ServerNetworks>.Instance);
        var client = Join(0, 100);
        var server = new ServerNetworkMember { ServerNetworkId = "x", Name = "alpha" };
        Assert.Empty(none.GetAll());
        Assert.Null(none.Find(Alpha));
        Assert.Null(none.Locate(client));
        Assert.Equal(new ServerNetworkResult(false), await none.MoveAsync(client, server));
        Assert.Equal(new ServerNetworkResult(false), await none.SayAsync(server, "hello"));
        Assert.Null(await none.DetectMoveAsync(client, CancellationToken.None));
        Assert.False(await none.IsMovingAwayAsync(client, CancellationToken.None));
    }

    [Fact]
    public async Task A_network_can_be_used_beside_a_broken_provider()
    {
        await _test.StartAsync();
        var client = Join(0, 100);
        _proxy.Happen("alpha", "player.joined", new PlayerJoined { Connection = 9, Id = "100", Name = "P100" });
        await _test.ReadAsync("alpha");
        var network = Assert.Single(_networks.GetAll());
        Assert.Null(network.Monitored);
        Assert.Equal(network.Id, _networks.Find(Alpha)!.Id);
        Assert.Equal(_test.Servers, network.Servers.Select(server => server.Monitored));
        Assert.Equal(("alpha", 1), (_networks.Locate(client)!.Name, _networks.Locate(client)!.ClientCount));

        Assert.True((await _networks.MoveAsync(client, network.Servers[1])).Success);
        Assert.Equal((9ul, "bravo"), (_proxy.Received.Last().Message.Read<Move>().Connection, _proxy.Received.Last().Message.Read<Move>().To));
        Assert.True((await _networks.SayAsync(network.Servers[1], "hello")).Success);
        Assert.False((await _networks.MoveAsync(client, network.Servers[1] with { Name = "nowhere" })).Success);
        Assert.False((await _networks.SayAsync(new ServerNetworkMember { ServerNetworkId = "broken", Name = "x" }, "hello")).Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_join_goes_on_if_a_provider_fails_or_never_answers(bool fails)
    {
        var networks = new ServerNetworks([new Broken { Hangs = !fails }], NullLogger<ServerNetworks>.Instance);
        GroupTests.SetProxiedPlayers(Alpha, networks);
        var client = Join(0, 100);
        GroupTests.OnProxiedPlayers<object?>(Alpha, "Expect", client);
        Assert.Equal((true, null), await GroupTests.OnProxiedPlayers<Task<(bool, ClientMove?)>>(Alpha, "TakeOverAsync", client).WaitAsync(TimeSpan.FromSeconds(5)));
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
        await _test.StartAsync();
        var client = Join(0, 100);
        var type = new CsPluginCompiler(NullLogger<CsPluginCompiler>.Instance)
            .CompileFromSource(script, "Script.cs", new CsPluginLoadContext()).GetType("Script")!;
        var plugin = Activator.CreateInstance(type, _networks)!;
        var network = _networks.GetAll().Single();
        await IManagementEventSubscriptions.InvokeEventAsync(new ClientMoveEvent
            { Client = client, Move = new ClientMove { Network = network, From = network.Servers[0], To = network.Servers[1] } }, CancellationToken.None);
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
