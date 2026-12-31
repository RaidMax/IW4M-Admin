using System.Reflection;
using Data.Context;
using Data.Models;
using Data.Models.Client;
using Data.Models.Server;
using IW4MAdmin.Application.Meta;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore.Dtos.Meta.Responses;
using SharedLibraryCore.QueryHelper;
using WebfrontCore.Components.Features.Clients.Components;
using WebfrontCore.Controllers.API.Models;
using WebfrontCore.Core.Services;

namespace ZombieStats.Tests;

public sealed class ConnectionHistoryTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ConnectionsResourceQueryHelper _helper = null!;
    private int _clientId;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var factory = new Factory(new DbContextOptionsBuilder().UseSqlite(_connection).Options);
        await using var context = factory.CreateContext();
        await context.Database.MigrateAsync();
        var client = new EFClient
        {
            NetworkId = 998877,
            GameName = Reference.Game.T5,
            CurrentAlias = new EFAlias { Name = "Test", Link = new EFAliasLink() },
            AliasLink = new EFAliasLink()
        };
        context.Clients.Add(client);
        context.Servers.Add(new EFServer { ServerId = 1, Port = 28960 });
        await context.SaveChangesAsync();
        _clientId = client.ClientId;
        _helper = new ConnectionsResourceQueryHelper(NullLogger<ConnectionsResourceQueryHelper>.Instance, factory);
    }

    /// <summary>The sparkline asked for the next page for ever when the history was exactly one page long.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(250)]
    public async Task The_activity_sparkline_reads_each_connection_once(int connections)
    {
        await AddConnections(connections);
        var service = DispatchProxy.Create<IWebfrontDataService, MetaService>();
        var meta = (MetaService)(object)service;
        meta.Helper = _helper;
        var sparkline = new ClientActivitySparkline
        {
            DataService = service, Logger = NullLogger<ClientActivitySparkline>.Instance, TimeProvider = TimeProvider.System, ClientId = _clientId
        };

        await (Task)typeof(ClientActivitySparkline).GetMethod("LoadActivityDataAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sparkline, null)!;

        Assert.False(meta.GaveUp);
        Assert.Equal(connections, meta.Returned.Count);
        Assert.Equal(connections, meta.Returned.Distinct().Count());
    }

    private async Task AddConnections(int count)
    {
        await using var context = new Factory(new DbContextOptionsBuilder().UseSqlite(_connection).Options).CreateContext();
        // pairs share a time, so a page can end between two equal ones
        context.ConnectionHistory.AddRange(Enumerable.Range(0, count).Select(i => new EFClientConnectionHistory
        {
            ClientId = _clientId,
            ServerId = 1,
            CreatedDateTime = DateTime.UtcNow.Date.AddDays(-1).AddMinutes(-(i / 2)),
            ConnectionType = i % 2 == 0 ? Reference.ConnectionType.Disconnect : Reference.ConnectionType.Connect
        }));
        await context.SaveChangesAsync();
    }

    public Task DisposeAsync() => _connection.DisposeAsync().AsTask();

    public class MetaService : DispatchProxy
    {
        public ConnectionsResourceQueryHelper Helper = null!;
        public readonly List<long> Returned = [];
        public bool GaveUp;
        private int _calls;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Assert.Equal(nameof(IWebfrontDataService.GetClientMetaAsync), method!.Name);
            return GetMeta((ClientMetaRequest)args![0]!);
        }

        private async Task<IEnumerable<BaseMetaResponse>> GetMeta(ClientMetaRequest request)
        {
            if (++_calls > 20)
            {
                GaveUp = true;
                return [];
            }

            var result = await Helper.QueryResource(new ClientPaginationRequest
            {
                ClientId = request.ClientId, Count = request.Count, Offset = request.Offset, Before = DateTime.UtcNow
            });
            Returned.AddRange(result.Results.Select(r => r.MetaId));
            return result.Results;
        }
    }
}
