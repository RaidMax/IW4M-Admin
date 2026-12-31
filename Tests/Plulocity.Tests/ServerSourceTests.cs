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
        Set("_coreEventHandler", Events());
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

    private static CoreEventHandler Events() => new(NullLogger<CoreEventHandler>.Instance);
    private void Set(string field, object value) => typeof(ApplicationManager).GetField(field, Hidden | BindingFlags.Public)!.SetValue(_manager, value);
    private Task Call(string method, params object?[] args) => (Task)typeof(ApplicationManager).GetMethod(method, Hidden)!.Invoke(_manager, args)!;

    private static ServerConfiguration At(string address) => new() { IPAddress = address, Port = 1 };
    private Task Edit(params string[] servers) =>
        Call("ReconcileServersWithConfigAsync", new ApplicationConfiguration { Servers = servers.Select(At).ToArray() });

    /// <summary>Running already, however they came to be.</summary>
    private void Run(params string[] servers)
    {
        foreach (var address in servers) _servers[$"{address}:1"] = Factory_.Make(At(address));
    }

    private void Wait(string address) => _offline[$"{address}:1"] = (IW4MServer)Factory_.Make(At(address));

    private void AreInSettings(params string[] servers)
    {
        foreach (var (key, server) in _servers.Concat(_offline.Select(waiting => KeyValuePair.Create(waiting.Key, (Server)waiting.Value))))
            server.ServerConfig.IsInSettings = servers.Contains(key);
    }

    [Fact]
    public async Task A_server_that_was_never_in_the_settings_stays()
    {
        Run("own", "dynamic");
        Wait("waiting");
        AreInSettings("own:1");

        await Edit("own");
        await Edit("own"); // and at the next one, too
        Assert.Equal(["dynamic:1", "own:1"], _servers.Keys.Order());
        Assert.Equal(["waiting:1"], _offline.Keys);
        Assert.Empty(_factory.Created);
    }

    [Fact]
    public async Task A_server_that_is_taken_out_of_the_settings_is_removed()
    {
        Run("own", "other", "dynamic");
        Wait("waiting");
        AreInSettings("own:1", "other:1", "waiting:1");

        await Edit("own");
        Assert.Equal(["dynamic:1", "own:1"], _servers.Keys.Order());
        Assert.Empty(_offline);

        await Edit(); // the last ones as well
        Assert.Equal(["dynamic:1"], _servers.Keys);
    }

    [Fact]
    public async Task A_dynamic_server_that_is_put_in_the_settings_belongs_to_them_from_then_on()
    {
        Run("dynamic");
        Wait("waiting");

        await Edit("dynamic", "waiting");
        Assert.Equal(["dynamic:1"], _servers.Keys);
        Assert.Equal(["waiting:1"], _offline.Keys);
        Assert.Empty(_factory.Created); // it goes on as it is

        await Edit();
        Assert.Empty(_servers);
        Assert.Empty(_offline);
    }

    [Fact]
    public async Task A_dynamic_server_that_was_saved_is_removed_when_it_is_taken_out()
    {
        Run("own", "saved");
        AreInSettings("own:1");
        Set("ConfigHandler", DispatchProxy.Create<IConfigurationHandlerV2<ApplicationConfiguration>, Saved>());
        await Call("PersistServerConfigurationAsync", _servers["saved:1"].ServerConfig);

        // before IW4MAdmin has seen the file that it wrote itself
        await Edit("own");
        Assert.Equal(["own:1"], _servers.Keys);
    }

    [Fact]
    public async Task A_server_that_cannot_be_removed_is_tried_again()
    {
        Run("stuck");
        AreInSettings("stuck:1");
        Set("_coreEventHandler", null!); // so that it fails

        await Edit();
        Assert.Equal(["stuck:1"], _servers.Keys);
        Set("_coreEventHandler", Events());
        await Edit();
        Assert.Empty(_servers);
    }

    [Fact]
    public async Task What_the_settings_have_at_the_start_is_remembered()
    {
        _source.Answers = [() => [At("x")]];
        _factory.Fails = true;
        await Assert.ThrowsAsync<ServerException>(() => Call("InitializeServers"));
        Assert.Equal(["own"], _factory.Created.Where(server => server.IsInSettings).Select(server => server.IPAddress)); // and not the one of the plugin
        Assert.Equal(2, _factory.Created.Count);
    }

    [Fact]
    public async Task A_dynamic_server_that_cannot_be_reached_is_an_error()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => _manager.AddServerAsync(At("b"), false));
        Assert.Empty(_offline);
        Assert.Empty(_servers);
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

    /// <summary>What a proxy sends. Each connection gets the next of these answers, and is cut after it.</summary>
    private sealed class LogStream : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public List<string> Requests { get; } = [];
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public LogStream(params string[] answers)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                foreach (var answer in answers)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    var buffer = new byte[4096];
                    var stream = client.GetStream();
                    var request = Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer));
                    lock (Requests) Requests.Add(request);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer.StartsWith("HTTP/") ? answer
                        : $"HTTP/1.1 200 OK\r\nContent-Type: application/x-ndjson\r\nConnection: close\r\n\r\n{answer}"));
                }
            });
        }

        public void Dispose() => _listener.Stop();
    }

    private static string Lines(string key, string data, int missed = 0) =>
        System.Text.Json.JsonSerializer.Serialize(new { type = "log", next_key = key, missed, data }) + "\n";

    private static async Task<List<string>> Read(string address, int count)
    {
        var type = typeof(ApplicationManager).Assembly.GetType("IW4MAdmin.Application.IO.GameLogReaderStream", true)!;
        var logger = typeof(NullLogger<>).MakeGenericType(type).GetField("Instance")!.GetValue(null);
        var parser = new IW4MAdmin.Application.EventParsers.BaseEventParser(GroupTests.Regexes(), NullLogger.Instance, new ApplicationConfiguration(), null!);
        var reader = (IGameLogReader)Activator.CreateInstance(type, new[] { new Uri(address), new Uri("file:///alpha") }, parser, logger, TimeProvider.System)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = new List<string>();
        await foreach (var gameEvent in reader.ReadEventsAsync(null!, timeout.Token))
        {
            events.Add(gameEvent.Data);
            if (events.Count == count) break;
        }

        return events;
    }

    /// <summary>The password is not part of the request's address, and the key says where to go on after a cut.</summary>
    [Theory]
    [InlineData("http+stream://:p%40ss%3Aw%2Frd@127.0.0.1:{0}/", ":p@ss:w/rd")]
    [InlineData("http+stream://127.0.0.1:{0}/", null)]
    public async Task A_streamed_log_goes_on_where_it_was(string address, string? login)
    {
        using var server = new LogStream(
            Lines("7:1", "") + "\n\n" + Lines("7:2", "  0:01 say;1;0;Ann;one\r\n") + "{\"something\":\"new\"}\n" + Lines("7:4", "  0:02 say;1;0;Ann;two\n  0:02 say;1;0;Ann;three\n") + Lines("7:9", "cut here")[..20],
            "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n\r\n",
            Lines("7:9", "  0:03 say;1;0;Ann;four\n", missed: 4));

        Assert.Equal(["one", "two", "three", "four"], await Read(string.Format(address, server.Port), 4));

        Assert.Equal(["next", "7%3A4", "7%3A4"], server.Requests.Select(request => request.Split(' ')[1].Split('/')[3]));
        Assert.All(server.Requests, request =>
        {
            Assert.Equal("/alpha", Encoding.ASCII.GetString(Convert.FromBase64String(Uri.UnescapeDataString(request.Split(' ')[1].Split('/')[2]))));
            Assert.Contains("Accept: application/x-ndjson", request);
            Assert.DoesNotContain("p%40ss", request);
            var header = request.Split("\r\n").FirstOrDefault(line => line.StartsWith("Authorization: Basic "));
            Assert.Equal(login, header is null ? null : Encoding.UTF8.GetString(Convert.FromBase64String(header.Split(' ')[2])));
        });
    }

    private class Source : IServerSource
    {
        public Func<IReadOnlyList<ServerConfiguration>>[] Answers { get; set; } = [];
        public bool HasServers => Answers.Length > 0;
        public IEnumerable<Task<IReadOnlyList<ServerConfiguration>>> GetServersAsync(IManager manager, CancellationToken token) =>
            Answers.Select(answer => Task.Run(answer, token));
    }

    public class Saved : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Task.CompletedTask;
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
        public static Server Make(ServerConfiguration configuration)
        {
            var server = Check.Server(new Data.Models.Server.EFServer { Port = configuration.Port });
            GroupTests.SetProxiedPlayers(server, new IW4MAdmin.Application.Misc.ServerNetworks([], NullLogger<IW4MAdmin.Application.Misc.ServerNetworks>.Instance));
            typeof(Server).GetField("<ServerConfig>k__BackingField", Hidden)!.SetValue(server, configuration);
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
