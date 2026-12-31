using Data.Context;
using Data.Models;
using Data.Models.Client;
using Data.Models.Server;
using Data.Models.Zombie;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace ZombieStats.Tests;

public sealed class DatabaseTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private Factory _factory = null!;
    private int _clientId;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _factory = new Factory(new DbContextOptionsBuilder().UseSqlite(_connection).Options);
        await using var context = _factory.CreateContext();
        await context.Database.MigrateAsync();
        var client = new EFClient
        {
            NetworkId = 998877,
            GameName = Reference.Game.T5,
            CurrentAlias = new EFAlias { Name = "Test", Link = new EFAliasLink() },
            AliasLink = new EFAliasLink()
        };
        context.Clients.Add(client);
        context.Servers.AddRange(new EFServer { ServerId = 1, Port = 28960 }, new EFServer { ServerId = 2, Port = 28961 });
        await context.SaveChangesAsync();
        _clientId = client.ClientId;
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1L)]
    public async Task Aggregate_dedupe_rejects_duplicate_lifetime_and_per_server_rows(long? serverId)
    {
        await using var context = _factory.CreateContext();
        context.ZombieClientStatAggregates.Add(new ZombieAggregateClientStat { ClientId = _clientId, ServerId = serverId });
        await context.SaveChangesAsync();
        context.ZombieClientStatAggregates.Add(new ZombieAggregateClientStat { ClientId = _clientId, ServerId = serverId });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Equal(19, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
    }

    [Fact]
    public async Task Lifetime_and_separate_server_aggregates_can_coexist_and_dedupe_updates_with_the_row()
    {
        await using var context = _factory.CreateContext();
        var lifetime = new ZombieAggregateClientStat { ClientId = _clientId };
        var perServer = new ZombieAggregateClientStat { ClientId = _clientId, ServerId = 1 };
        context.ZombieClientStatAggregates.AddRange(lifetime, perServer);
        await context.SaveChangesAsync();
        perServer.ServerId = 2;
        await context.SaveChangesAsync();
        context.ZombieClientStatAggregates.Add(new ZombieAggregateClientStat { ClientId = _clientId, ServerId = 1 });
        await context.SaveChangesAsync();
        Assert.Equal(3, await context.ZombieClientStatAggregates.CountAsync());
        Assert.Equal(-1L, context.Entry(lifetime).Property<long>(DatabaseContext.ZombieAggregateDedupeServerIdColumn).CurrentValue);
        Assert.Equal(2L, context.Entry(perServer).Property<long>(DatabaseContext.ZombieAggregateDedupeServerIdColumn).CurrentValue);
    }

    [Fact]
    public async Task Update_from_before_zombie_statistics_joins_doubled_maps_and_keeps_their_snapshots()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var context = new Factory(new DbContextOptionsBuilder().UseSqlite(connection).Options).CreateContext();
        var migrator = context.GetService<IMigrator>();
        var previous = context.Database.GetMigrations().TakeWhile(m => !m.EndsWith("AddZombieSkillInputs")).Last();
        await migrator.MigrateAsync(previous);
        await context.Database.ExecuteSqlRawAsync("""
            INSERT INTO EFServers (ServerId, Active, Port, IsPasswordProtected) VALUES (1, 1, 28960, 0);
            INSERT INTO EFMaps (MapId, Name, Game, CreatedDateTime) VALUES (1, 'zm_tomb', 7, '2026-01-01'), (2, 'zm_tomb', 7, '2026-01-01'), (3, 'zm_tomb', 6, '2026-01-01');
            INSERT INTO EFServerSnapshot (Active, CapturedAt, PeriodBlock, ServerId, MapId, ClientCount, ConnectionInterrupted)
            VALUES (1, '2026-01-01', 1, 1, 1, 0, 0), (1, '2026-01-01', 2, 1, 2, 0, 0), (1, '2026-01-01', 3, 1, 3, 0, 0);
            """);
        await migrator.MigrateAsync();
        Assert.Equal(new[] { 1, 3 }, await context.Maps.OrderBy(map => map.MapId).Select(map => map.MapId).ToListAsync());
        Assert.Equal(new[] { 1, 1, 3 }, await context.ServerSnapshots.OrderBy(s => s.PeriodBlock).Select(s => s.MapId).ToListAsync());
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task A_new_map_on_many_servers_at_once_is_added_once()
    {
        var path = Path.Combine(Path.GetTempPath(), $"maps-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new Factory(new DbContextOptionsBuilder().UseSqlite($"Data Source={path};Pooling=False").Options);
            await using var context = factory.CreateContext();
            await context.Database.MigrateAsync();
            var maps = new SharedLibraryCore.Repositories.MapRepository(factory);
            var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => maps.GetOrCreateMapId("zm_tomb", Reference.Game.T6))));
            Assert.Single(ids.Distinct());
            Assert.NotEqual(ids[0], await maps.GetOrCreateMapId("zm_tomb", Reference.Game.T7));
            Assert.Equal(2, await context.Maps.CountAsync());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Servers_that_start_together_share_their_new_performance_bucket()
    {
        var servers = new Data.Helpers.LookupCache<EFServer>(NullLogger<Data.Helpers.LookupCache<EFServer>>.Instance, _factory);
        await using (var context = _factory.CreateContext())
        {
            foreach (var server in context.Servers) server.EndPoint = $"127.0.0.1:{server.Port}";
            await context.SaveChangesAsync();
        }
        await servers.InitializeAsync();
        var stats = new IW4MAdmin.Plugins.Stats.Helpers.StatManager(NullLogger<IW4MAdmin.Plugins.Stats.Helpers.StatManager>.Instance,
            _factory, new Stats.Config.StatsConfiguration(), null!, servers, null!);
        await Task.WhenAll(new[] { (1, 28960), (2, 28961) }.Select(server => stats.EnsureServerAdded(Check.Server(new EFServer
            { ServerId = server.Item1, Port = server.Item2, PerformanceBucket = new() { Code = "zombies" } }), CancellationToken.None)));
        await using var check = _factory.CreateContext();
        var bucket = await check.PerformanceBuckets.SingleAsync();
        Assert.Equal("zombies", bucket.Code);
        Assert.All(await check.Servers.ToListAsync(), server => Assert.Equal(bucket.PerformanceBucketId, server.PerformanceBucketId));
    }

    [Fact]
    public async Task A_bucket_that_could_not_be_saved_is_tried_again()
    {
        await using var context = _factory.CreateContext();
        (await context.Servers.SingleAsync(server => server.ServerId == 1)).EndPoint = "127.0.0.1:28960";
        await context.SaveChangesAsync();
        var servers = new Data.Helpers.LookupCache<EFServer>(NullLogger<Data.Helpers.LookupCache<EFServer>>.Instance, _factory);
        await servers.InitializeAsync();
        var stats = new IW4MAdmin.Plugins.Stats.Helpers.StatManager(NullLogger<IW4MAdmin.Plugins.Stats.Helpers.StatManager>.Instance,
            _factory, new Stats.Config.StatsConfiguration(), null!, servers, null!);
        var server = Check.Server(new EFServer { ServerId = 1, Port = 28960, PerformanceBucket = new() { Code = "zombies" } });
        Task<int?> Saved() => context.Servers.Where(row => row.ServerId == 1).Select(row => row.PerformanceBucketId).SingleAsync();

        await context.Database.ExecuteSqlRawAsync("CREATE TRIGGER locked BEFORE UPDATE ON EFServers BEGIN SELECT RAISE(ABORT, 'locked'); END;");
        await stats.EnsureServerAdded(server, CancellationToken.None);
        Assert.Null(await Saved());
        await context.Database.ExecuteSqlRawAsync("DROP TRIGGER locked;");
        await stats.EnsureServerAdded(server, CancellationToken.None);
        Assert.NotNull(await Saved());
    }

    [Fact]
    public async Task Date_time_offsets_roundtrip_and_sql_ordering_follow_chronological_instants()
    {
        await using var context = _factory.CreateContext();
        var earlier = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.FromHours(2));
        var later = new DateTimeOffset(2026, 1, 1, 11, 0, 0, TimeSpan.Zero);
        context.ZombieMatches.AddRange(new ZombieMatch { MatchStartDate = later }, new ZombieMatch { MatchStartDate = earlier });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var dates = await context.ZombieMatches.OrderBy(m => m.MatchStartDate).Select(m => m.MatchStartDate).ToListAsync();
        Assert.Equal(new[] { earlier, later }, dates);
        Assert.Single(await context.ZombieMatches.Where(m => m.MatchStartDate >= later).ToListAsync());
        Assert.All(dates, date => Assert.Equal(TimeSpan.Zero, date.Offset));
        Assert.Single(await context.ZombieMatches.Where(m => m.MatchStartDate == earlier.ToUniversalTime()).ToListAsync());
    }

    public Task DisposeAsync() => _connection.DisposeAsync().AsTask();
}
