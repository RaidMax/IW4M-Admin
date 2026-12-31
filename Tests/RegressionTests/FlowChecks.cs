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
