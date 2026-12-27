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
    private readonly HashSet<string> _inSettings = [];
    private readonly Factory_ _factory;
    private readonly Source _source = new();

    public ServerSourceTests()
    {
        Set("_logger", NullLogger.Instance);
        Set("_servers", _servers);
        Set("_offlineServers", _offline);
        Set("_serversInSettings", _inSettings);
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

    [Fact]
    public async Task A_server_that_was_never_in_the_settings_stays()
    {
        _inSettings.Add("own:1");
        Run("own", "dynamic");
        Wait("waiting");

        await Edit("own");
        await Edit("own"); // and at the next one, too
        Assert.Equal(["dynamic:1", "own:1"], _servers.Keys.Order());
        Assert.Equal(["waiting:1"], _offline.Keys);
        Assert.Empty(_factory.Created);
    }

    [Fact]
    public async Task A_server_that_is_taken_out_of_the_settings_is_removed()
    {
        _inSettings.UnionWith(["own:1", "other:1", "waiting:1"]);
        Run("own", "other", "dynamic");
        Wait("waiting");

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
        _inSettings.Add("own:1");
        Set("ConfigHandler", DispatchProxy.Create<IConfigurationHandlerV2<ApplicationConfiguration>, Saved>());
        await Call("PersistServerConfigurationAsync", At("saved"));

        // before IW4MAdmin has seen the file that it wrote itself
        await Edit("own");
        Assert.Equal(["own:1"], _servers.Keys);
    }

    [Fact]
    public async Task A_server_that_cannot_be_removed_is_tried_again()
    {
        _inSettings.Add("stuck:1");
        Run("stuck");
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
        Assert.Equal(["own:1"], _inSettings); // and not the one of the plugin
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
