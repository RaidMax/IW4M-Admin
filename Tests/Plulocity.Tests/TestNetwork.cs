using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Data.Models.Server;
using IW4MAdmin.Application.Misc;
using IW4MAdmin.Application.RConParsers;
using IW4MAdmin.Plugins.Plulocity.Configuration;
using IW4MAdmin.Plugins.Plulocity.Link;
using IW4MAdmin.Plugins.Plulocity.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;

namespace Plulocity.Tests;

/// <summary>The plugin with a network, all of whose servers are monitored through it.</summary>
internal sealed class TestNetwork : IDisposable
{
    private readonly FakeNetwork _proxy;
    private readonly IManager _manager = DispatchProxy.Create<IManager, GroupTests.FakeManager>();
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public GroupTests.FakeManager Manager => (GroupTests.FakeManager)(object)_manager;
    public NetworkService Networks { get; } = new(NullLogger<NetworkService>.Instance, new DefaultSettings());
    public NetworkGroups Groups { get; }
    public List<Server> Servers { get; }

    public TestNetwork(FakeNetwork proxy)
    {
        _proxy = proxy;
        var settings = new PlulocityConfiguration { Networks = [new NetworkConfiguration { Link = proxy.Line }] };
        var appConfig = new ApplicationConfiguration { Servers = [] };
        Manager.Parsers = [Parser()];
        Servers = proxy.Servers.Select(server => Server(server.Name, int.Parse(server.State.Address.Split(':')[1]), Manager)).ToList();
        Manager.Servers = Servers;
        Groups = new NetworkGroups(NullLogger<NetworkGroups>.Instance, settings, Networks, appConfig,
            new ManagedServers(NullLogger<ManagedServers>.Instance, appConfig, TimeProvider.System), TimeProvider.System) { PositionsDirectory = null };
        Servers.ForEach(server => GroupTests.SetNetworks(server, () => [Groups]));
    }

    public NetworkLink Link => ((ConcurrentDictionary<string, NetworkLink>)typeof(NetworkGroups).GetField("_links", Hidden)!.GetValue(Groups)!).Values.Single();

    public async Task StartAsync()
    {
        await Groups.UpdateAllAsync(_manager, CancellationToken.None);
        await FakeNetwork.Until(() => Link.Servers.Count == Servers.Count);

        foreach (var server in Servers)
        {
            typeof(Server).GetProperty("Connection", Hidden)!.SetValue(server, await Groups.ConnectAsync(server,
                new ServerConfiguration { IPAddress = "127.0.0.1", Port = server.ResolvedIpEndPoint.Port }, CancellationToken.None));
        }

        await Groups.UpdateAllAsync(_manager, CancellationToken.None);
    }

    /// <summary>Takes in all that has happened on a server</summary>
    public async Task<List<object>> ReadAsync(string name)
    {
        var linked = Link.Find(name)!;
        await FakeNetwork.Until(() => linked.Received == (_proxy[name].Start, _proxy[name].Sequence));
        return await ReadAsync(linked);
    }

    public static async Task<List<object>> ReadAsync(LinkedServer linked)
    {
        var all = new List<object>();
        using var stop = new CancellationTokenSource(200);
        try { await foreach (var item in linked.ReadAsync(stop.Token)) all.Add(item); }
        catch (OperationCanceledException) { }
        return all;
    }

    private static BaseRConParser Parser() => new(NullLogger<BaseRConParser>.Instance, GroupTests.Regexes()) { Name = "Plutonium T6 Parser (2024)" };

    public static Server Server(string name, int port, GroupTests.FakeManager manager)
    {
        var server = Check.Server(new EFServer { ServerId = port, Port = port }, Data.Models.Reference.Game.T6);
        void Set(string property, object value) => typeof(Server).GetProperty(property, Hidden)!.SetValue(server, value);
        Set("Manager", manager);
        Set("Maps", new List<Map>());
        Set("ResolvedIpEndPoint", new IPEndPoint(IPAddress.Loopback, port));
        Set("Hostname", name);
        Set("MaxClients", 18);
        Set("ChatHistory", new List<SharedLibraryCore.Dtos.ChatInfo>());
        server.EventParser = DispatchProxy.Create<IEventParser, GroupTests.Parser>();
        server.RconParser = Parser();
        typeof(IW4MAdmin.IW4MServer).GetField("_serviceProvider", Hidden)!.SetValue(server, new ServiceCollection().BuildServiceProvider());
        typeof(IW4MAdmin.IW4MServer).GetField("_translationLookup", Hidden)!.SetValue(server, Utilities.CurrentLocalization?.LocalizationIndex);
        typeof(IW4MAdmin.IW4MServer).GetField("_stateChecker", Hidden)!.SetValue(server, DispatchProxy.Create<IServerStateChecker, GroupTests.NoError>());
        GroupTests.SetProxiedPlayers(server, new ServerNetworks([], NullLogger<ServerNetworks>.Instance));
        return server;
    }

    public void Dispose()
    {
        Groups.OnUnload(_manager, CancellationToken.None);
        _proxy.Dispose();
    }
}
