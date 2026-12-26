using System.Reflection;
using SharedLibraryCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Data.Models.Server;
using Data.Models;
using Data.Helpers;
using Data.Abstractions;
using System.Runtime.CompilerServices;
using IW4MAdmin.Application;
using IW4MAdmin;
using IW4MAdmin.Application.Services;
using IW4MAdmin.Plugins.Stats.Client;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Game;

static class FlowChecks
{
    static IW4MServer EmptyServer() => (IW4MServer)RuntimeHelpers.GetUninitializedObject(typeof(IW4MServer));

    /// <summary>
    /// Older versions stored a server under the address it reports, not the configured one. Upgrading must
    /// not give it a second entry, and must never hand one server another's.
    /// </summary>
    public static async Task ServerIdentity(IDatabaseContextFactory factory)
    {
        await using (var context = factory.CreateContext())
        {
            context.Servers.AddRange(new[] { 9001, 9002, 9003, 9004 }.Select(port => new EFServer
            { ServerId = port, Port = port, EndPoint = $"10.0.0.5:{port}", GameName = port == 9004 ? Reference.Game.IW4 : Reference.Game.T6 }));
            await context.SaveChangesAsync();
        }

        var cache = new LookupCache<EFServer>(NullLogger<LookupCache<EFServer>>.Instance, factory);
        await cache.InitializeAsync();
        await using var provider = new ServiceCollection().AddSingleton(factory).BuildServiceProvider();
        var manager = DispatchProxy.Create<IManager, ManagerProxy>();
        var servers = ((ManagerProxy)(object)manager).Servers;

        IW4MServer Add(string address, int port, string reported)
        {
            var server = EmptyServer();
            void Set(string name, object value)
            {
                for (var type = typeof(IW4MServer); type != null; type = type.BaseType)
                {
                    const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    if (type.GetField(name, any) is { } field) { field.SetValue(server, value); return; }
                    if (type.GetProperty(name, any) is { } property) { property.SetValue(server, value); return; }
                }
                throw new MissingMemberException(name);
            }

            Set("<ServerConfig>k__BackingField", new ServerConfiguration()); Set("IP", address); Set("Port", port); Set("Hostname", $"Server {port}"); Set("GameName", Server.Game.T6);
            Set("Manager", manager); Set("ServerLogger", NullLogger<Server>.Instance); Set("_serverCache", cache);
            Set("_serviceProvider", provider); Set("_reportedAddress", reported);
            Set("_appConfig", new ApplicationConfiguration { Servers = [new ServerConfiguration { IPAddress = "10.0.0.5", Port = 9003 }] });
            servers.Add(server);
            return server;
        }

        async Task<string> EntryOf(IW4MServer server)
        {
            await server.EnsureServerAdded();
            await using var context = factory.CreateContext(false);
            var row = await context.Servers.SingleAsync(s => s.EndPoint == server.Id);
            return row.ServerId == server.ListenPort ? "kept" : "new";
        }

        servers.Clear();
        var moved = Add("play.example.com", 9001, "10.0.0.5");
        Check.Equal("kept", await EntryOf(moved), "A server stored under its reported address keeps its entry");
        Check.Equal("kept", await EntryOf(moved), "It is found by the configured address from then on");
        var first = Add("one.example.com", 9002, "10.0.0.5");
        Add("two.example.com", 9002, "10.0.0.5");
        Check.Equal("new", await EntryOf(first), "Two servers reporting one address don't take the entry");
        Check.Equal("new", await EntryOf(Add("three.example.com", 9003, "10.0.0.5")), "Another configured server's entry is left alone");
        Check.Equal("new", await EntryOf(Add("four.example.com", 9004, "10.0.0.5")), "An entry for another game is left alone");
        Check.Equal("new", await EntryOf(Add("five.example.com", 9005, "0.0.0.0")), "A server that reports no address gets its own entry");
        servers.Clear();
    }

    /// <summary>A restart has to start the same program again, however it was started the first time.</summary>
    public static void RestartCommandLine()
    {
        string Line(string process, params string[] commandLine)
        {
            var result = ((string File, List<string> Arguments))typeof(ApplicationManager).Assembly
                .GetType("IW4MAdmin.Application.ProcessRestart")!
                .GetMethod("GetCommandLine", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [process, "/app/Lib/IW4MAdmin.dll", commandLine])!;
            return string.Join(' ', result.Arguments.Prepend(result.File));
        }

        Check.Equal("/usr/bin/dotnet /app/Lib/IW4MAdmin.dll --a b", Line("/usr/bin/dotnet", "Lib/IW4MAdmin.dll", "--a", "b"),
            "Restart names the dll again when dotnet runs it");
        Check.Equal("/app/IW4MAdmin", Line("/app/IW4MAdmin", "/app/IW4MAdmin.dll"), "Restart runs IW4MAdmin's own executable by itself");
    }

    public static async Task MatchScoreTest()
    {
        var server = EmptyServer();
        var client = new EFClient { ClientId = 42, NetworkId = 123, Score = 100 };
        client.SetAdditionalProperty("SessionScores", new List<(int, DateTime)>());
        typeof(Server).GetProperty("Clients")!.SetValue(server, new List<EFClient> { client });
        var ctor = typeof(HitCalculator).GetConstructors().Single();
        var calc = (HitCalculator)ctor.Invoke(ctor.GetParameters()
            .Select(p => p.Name == "logger" ? (object)NullLogger<HitCalculator>.Instance : null).ToArray());
        await calc.CalculateForEvent(new MatchEndEvent { Owner = server });
        Check.Equal(1, client.GetAdditionalProperty<List<(int, DateTime)>>("SessionScores").Count, "Match-end session score snapshot");
    }
}
