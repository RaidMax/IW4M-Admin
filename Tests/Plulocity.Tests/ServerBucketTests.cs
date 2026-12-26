using Data.Context;
using Data.Helpers;
using Data.Models.Client;
using Data.Models.Client.Stats;
using Data.Models.Server;
using IW4MAdmin.Plugins.Stats;
using Stats.Config;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore.Configuration;
using Stats.Client;
using Xunit;

namespace Plulocity.Tests;

public class ServerBucketTests
{
    [Fact]
    public async Task Players_are_rated_in_the_buckets_of_servers_that_are_not_in_the_settings()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        connection.Open();
        var contexts = new Factory(new DbContextOptionsBuilder().UseSqlite(connection).Options);
        await using (var context = contexts.CreateContext())
        {
            await context.Database.EnsureCreatedAsync();
        }

        var logs = new NullLoggerFactory();
        var calculator = new ServerDistributionCalculator(contexts,
            new DataValueCache<EFClientStatistics, Dictionary<string, Extensions.LogParams>>(
                new Logger<DataValueCache<EFClientStatistics, Dictionary<string, Extensions.LogParams>>>(logs), contexts),
            new DataValueCache<EFClientStatistics, double>(new Logger<DataValueCache<EFClientStatistics, double>>(logs), contexts),
            new StatsConfiguration { TopPlayersMinPlayTime = 60 }, new ApplicationConfiguration { Servers = [] });

        await using (var context = contexts.CreateContext())
        {
            context.Servers.Add(new EFServer { ServerId = 1, Port = 1, EndPoint = "a:1", HostName = "a" });
            context.Servers.Add(new EFServer
            {
                ServerId = 2, Port = 2, EndPoint = "b:2", HostName = "b", PerformanceBucket = new EFPerformanceBucket { Code = "zombies" }
            });

            foreach (var (client, server, skill) in new[] { (10, 1, 100), (11, 1, 300), (10, 2, 50), (12, 2, 400) })
            {
                if (context.Clients.Local.All(known => known.ClientId != client))
                {
                    context.Clients.Add(new EFClient { ClientId = client, NetworkId = client });
                }

                context.Set<EFClientStatistics>().Add(new EFClientStatistics
                {
                    ClientId = client, ServerId = server, Skill = skill, EloRating = 200, TimePlayed = 6000, UpdatedAt = DateTime.UtcNow
                });
            }

            await context.SaveChangesAsync();
        }

        await calculator.Initialize();
        Assert.NotNull(await calculator.GetRatingForZScore(0.5, "Zombies"));
        Assert.NotNull(await calculator.GetRatingForZScore(0.5, null));
        Assert.NotEqual(await calculator.GetZScoreForServerOrBucket(200, null, "zombies"),
            await calculator.GetZScoreForServerOrBucket(200, null, "default"));
        Assert.Null(await calculator.GetRatingForZScore(0.5, "unknown"));
    }
}
