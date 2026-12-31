using Data.Abstractions;
using Data.Context;
using Data.Helpers;
using Data.MigrationContext;
using Data.Models;
using Data.Models.Client;
using Data.Models.Client.Stats;
using Data.Models.Client.Stats.Reference;
using Data.Models.Server;
using IW4MAdmin.Application.Misc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Dtos;
using Xunit;

namespace Application.Tests;

public sealed class DailyPlaytimeTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DateTime _today = new(2026, 3, 1);
    private readonly TimeProvider _time = Substitute.For<TimeProvider>();
    private Factory _factory = null!;

    public async Task InitializeAsync()
    {
        _time.GetUtcNow().Returns(new DateTimeOffset(_today, TimeSpan.Zero).AddHours(20));
        await _connection.OpenAsync();
        _factory = new Factory(new DbContextOptionsBuilder().UseSqlite(_connection).Options);
        await using var context = _factory.CreateContext();
        await context.Database.EnsureCreatedAsync();
        context.Maps.Add(new EFMap { MapId = 1, Name = "mp_test", Game = Reference.Game.IW4 });
        context.Servers.AddRange(
            new EFServer { ServerId = 1, Port = 28960, GameName = Reference.Game.IW4 },
            new EFServer { ServerId = 2, Port = 28961, GameName = Reference.Game.IW4 },
            new EFServer { ServerId = 3, Port = 28962, GameName = Reference.Game.T6 });
        await context.SaveChangesAsync();
    }

    public Task DisposeAsync() => _connection.DisposeAsync().AsTask();

    [Fact]
    public async Task Without_snapshots_nobody_played()
    {
        var days = await Viewer().DailyPlaytimeAsync();
        Assert.Equal(30, days.Count);
        Assert.All(days, day => Assert.Equal(TimeSpan.Zero, day));
    }

    [Fact]
    public async Task Everybody_in_a_snapshot_counts_until_the_next_one()
    {
        await Save((1, _today, 3), (1, _today.AddTicks(1), 2), (2, _today, 1), (3, _today, 12));
        var viewer = Viewer();
        Assert.Equal(TimeSpan.FromMinutes(5 * 18), (await viewer.DailyPlaytimeAsync())[^1]);
        Assert.Equal(TimeSpan.FromMinutes(5 * 6), (await viewer.DailyPlaytimeAsync(Reference.Game.IW4))[^1]);
        Assert.Equal(TimeSpan.FromMinutes(5 * 12), (await viewer.DailyPlaytimeAsync(Reference.Game.T6))[^1]);
        Assert.Equal(TimeSpan.Zero, (await viewer.DailyPlaytimeAsync(Reference.Game.T4))[^1]);
    }

    [Fact]
    public async Task Each_snapshot_belongs_to_its_day_and_older_ones_are_left_out()
    {
        await Save((1, _today.AddTicks(-1), 1), (1, _today.AddDays(-1), 1), (1, _today.AddDays(-29), 4),
            (1, _today.AddDays(-29).AddTicks(-1), 100));
        var days = await Viewer().DailyPlaytimeAsync();
        Assert.Equal(TimeSpan.Zero, days[^1]);
        Assert.Equal(TimeSpan.FromMinutes(10), days[^2]);
        Assert.Equal(TimeSpan.FromMinutes(20), days[0]);
        Assert.Equal(TimeSpan.FromMinutes(30), TimeSpan.FromTicks(days.Sum(day => day.Ticks)));
    }

    private async Task Save(params (long ServerId, DateTime At, int Clients)[] snapshots)
    {
        await using var context = _factory.CreateContext();
        context.ServerSnapshots.AddRange(snapshots.Select(snapshot => new EFServerSnapshot
        {
            ServerId = snapshot.ServerId, MapId = 1, CapturedAt = snapshot.At, ClientCount = snapshot.Clients
        }));
        await context.SaveChangesAsync();
    }

    private ServerDataViewer Viewer() => new(NullLogger<ServerDataViewer>.Instance,
        Substitute.For<IDataValueCache<EFServerSnapshot, (int?, DateTime?)>>(),
        Substitute.For<IDataValueCache<EFClient, (int, int)>>(),
        Substitute.For<IDataValueCache<EFServerSnapshot, List<ClientHistoryInfo>>>(),
        Substitute.For<IDataValueCache<EFClientRankingHistory, int>>(), null!,
        new DataValueCache<EFServerSnapshot, List<ServerDataViewer.DailyClientCount>>(
            NullLogger<DataValueCache<EFServerSnapshot, List<ServerDataViewer.DailyClientCount>>>.Instance, _factory),
        new ApplicationConfiguration(), _time);

    private sealed class Factory(DbContextOptions options) : IDatabaseContextFactory
    {
        public DatabaseContext CreateContext(bool? enableTracking = true) => new SqliteDatabaseContext(options);
    }
}
