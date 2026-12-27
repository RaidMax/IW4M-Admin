using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using IW4MAdmin;
using IW4MAdmin.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Interfaces;
using Xunit;

namespace Plulocity.Tests;

/// <summary>What IW4MAdmin itself does with servers that come from a plugin instead of its settings.</summary>
[Collection("Shares the global translations and events")]
public class ServerSourceTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly ApplicationManager _manager = (ApplicationManager)RuntimeHelpers.GetUninitializedObject(typeof(ApplicationManager));
    private readonly ConcurrentDictionary<string, Server> _servers = new();
    private readonly ConcurrentDictionary<string, IW4MServer> _offline = new();
    private readonly Factory_ _factory;
    private readonly Source _source = new();

    public ServerSourceTests()
    {
        Set("_logger", NullLogger.Instance);
        Set("_servers", _servers);
        Set("_offlineServers", _offline);
        Set("_serverCancellationTokens", new ConcurrentDictionary<string, CancellationTokenSource>());
        Set("_isRunningTokenSource", new CancellationTokenSource());
        Set("_appConfig", new ApplicationConfiguration { Servers = [new ServerConfiguration { IPAddress = "own", Port = 1 }] });
        var polling = new TaskCompletionSource();
        polling.SetResult();
        Set("_isPolling", polling);
        Set("_serviceProvider", new ServiceCollection().AddSingleton<IServerSource>(_source)
            .AddSingleton(DispatchProxy.Create<ICsPluginServiceHost, NoParsers>()).BuildServiceProvider());
        var factory = DispatchProxy.Create<IGameServerInstanceFactory, Factory_>();
        _factory = (Factory_)(object)factory;
        Set("_serverInstanceFactory", factory);
    }

    private void Set(string field, object value) => typeof(ApplicationManager).GetField(field, Hidden)!.SetValue(_manager, value);
    private Task Call(string method, params object?[] args) => (Task)typeof(ApplicationManager).GetMethod(method, Hidden)!.Invoke(_manager, args)!;

    [Fact]
    public async Task Editing_the_settings_leaves_servers_of_plugins_alone()
    {
        foreach (var (key, plugin) in new[] { ("a:1", null), ("b:1", "Plugin") })
            _offline[key] = (IW4MServer)Factory_.Make(new ServerConfiguration { IPAddress = key[..1], Port = 1 }, plugin);
        _servers["c:1"] = Factory_.Make(new ServerConfiguration { IPAddress = "c", Port = 1 }, "Plugin");

        await Call("ReconcileServersWithConfigAsync", new ApplicationConfiguration { Servers = [] });

        Assert.Equal(["b:1"], _offline.Keys);
        Assert.Equal(["c:1"], _servers.Keys);

        // once they are in the settings, they are like any other there
        await Call("ReconcileServersWithConfigAsync", new ApplicationConfiguration { Servers = [new() { IPAddress = "b", Port = 1 }, new() { IPAddress = "c", Port = 1 }] });
        Assert.Equal((null, null), (_offline["b:1"].ManagedBy, _servers["c:1"].ManagedBy));
        await Call("ReconcileServersWithConfigAsync", new ApplicationConfiguration { Servers = [new() { IPAddress = "c", Port = 1 }] });
        Assert.Empty(_offline);
    }

    [Fact]
    public async Task A_server_of_a_plugin_that_does_not_answer_is_waited_for_once()
    {
        var server = new ServerConfiguration { IPAddress = "a", Port = 1 };
        Assert.Null(await _manager.AddManagedServerAsync(server, "Plugin"));
        Assert.Null(await _manager.AddManagedServerAsync(server, "Plugin"));
        Assert.Single(_factory.Created);
        Assert.Equal(("a:1", "Plugin"), (_offline.Single().Key, _offline.Single().Value.ManagedBy));
        Assert.True(await _manager.RemoveServerAsync("a:1"));
        Assert.Empty(_offline);

        // others are reported, as before
        await Assert.ThrowsAnyAsync<Exception>(() => _manager.AddServerAsync(new ServerConfiguration { IPAddress = "b", Port = 1 }, false));
        Assert.Empty(_offline);
    }

    [Fact]
    public async Task Servers_of_plugins_start_with_the_rest_and_none_twice()
    {
        _source.Answers = [() => [new() { IPAddress = "own", Port = 1 }, new() { IPAddress = "x", Port = 2 }], () => [new() { IPAddress = "y", Port = 3 }]];
        _factory.Fails = true;
        await Assert.ThrowsAsync<ServerException>(() => Call("InitializeServers"));
        Assert.Equal(["own:1", "x:2", "y:3"], _factory.Created.Select(server => $"{server.IPAddress}:{server.Port}"));
    }

    [Fact]
    public async Task Without_an_answer_from_the_plugin_there_is_no_start()
    {
        Set("_appConfig", new ApplicationConfiguration { Servers = [] });
        _source.Answers = [() => throw new InvalidOperationException("no proxy")];
        Assert.Equal("no proxy", (await Assert.ThrowsAsync<ServerException>(() => Call("InitializeServers"))).Message);
    }

    /// <summary>The way a real log server gets the login of its address.</summary>
    [Theory]
    [InlineData("http://:p%40ss%3Aw%2Frd@127.0.0.1:{0}/", ":p@ss:w/rd")]
    [InlineData("http://127.0.0.1:{0}/", null)]
    public async Task A_log_server_gets_the_login_in_a_header(string address, string? login)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var request = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[4096];
            var text = Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer));
            const string body = """{"success":true,"length":9,"data":"0:00 InitGame: \\a\\b\n","next_key":"k1"}""";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            return text;
        });
        var reader = Reader(string.Format(address, ((IPEndPoint)listener.LocalEndpoint).Port));

        Assert.Single(await reader.ReadEventsFromLog(0, 0, null!));
        var sent = await request;
        var path = Encoding.ASCII.GetString(Convert.FromBase64String(Uri.UnescapeDataString(sent.Split(' ')[1].Split('/')[2])));
        Assert.Equal("/alpha", path);
        Assert.DoesNotContain("p%40ss", sent);
        var header = sent.Split("\r\n").FirstOrDefault(line => line.StartsWith("Authorization: Basic "));
        Assert.Equal(login, header is null ? null : Encoding.UTF8.GetString(Convert.FromBase64String(header.Split(' ')[2])));
    }

    /// <summary>What the log is polled with has to know this one, to be quiet while a log server restarts.</summary>
    [Theory]
    [InlineData("http://127.0.0.1:{0}/")]
    [InlineData("http://:x@127.0.0.1:{0}/")]
    public async Task A_log_server_that_is_gone_is_a_connection_error(string address)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await Assert.ThrowsAsync<Refit.ApiRequestException>(() => Reader(string.Format(address, port)).ReadEventsFromLog(0, 0, null!));
    }

    private static IGameLogReader Reader(string address)
    {
        var type = typeof(ApplicationManager).Assembly.GetType("IW4MAdmin.Application.IO.GameLogReaderHttp", true)!;
        var logger = typeof(NullLogger<>).MakeGenericType(type).GetField("Instance")!.GetValue(null);
        var parser = new IW4MAdmin.Application.EventParsers.BaseEventParser(GroupTests.Regexes(), NullLogger.Instance, new ApplicationConfiguration(), null!);
        return (IGameLogReader)Activator.CreateInstance(type, new[] { new Uri(address), new Uri("file:///alpha") }, parser, logger)!;
    }

    private class Source : IServerSource
    {
        public Func<IReadOnlyList<ServerConfiguration>>[] Answers { get; set; } = [];
        public string Name => "Plugin";
        public bool HasServers => Answers.Length > 0;
        public IEnumerable<Task<IReadOnlyList<ServerConfiguration>>> GetServersAsync(IManager manager, CancellationToken token) =>
            Answers.Select(answer => Task.Run(answer, token));
    }

    public class NoParsers : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            Array.CreateInstance(method!.ReturnType.GetGenericArguments()[0], 0);
    }

    public class Factory_ : DispatchProxy
    {
        public List<ServerConfiguration> Created { get; } = [];
        public bool Fails { get; set; }

        /// <summary>Nothing is behind it, so it cannot be initialized</summary>
        public static Server Make(ServerConfiguration configuration, string? managedBy = null)
        {
            var server = Check.Server(new Data.Models.Server.EFServer { Port = configuration.Port });
            typeof(Server).GetField("<ServerConfig>k__BackingField", Hidden)!.SetValue(server, configuration);
            server.ManagedBy = managedBy;
            return server;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var configuration = (ServerConfiguration)args![0]!;
            lock (Created) Created.Add(configuration);
            return Fails ? throw new ServerException("down") : Make(configuration);
        }
    }
}
