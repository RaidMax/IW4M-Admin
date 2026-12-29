using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Models;
using Data.Models.Client;
using Data.Models.Client.Stats.Reference;
using Data.Models.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events;
using SharedLibraryCore.Events.Management;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;

namespace IW4MAdmin.Application.Misc
{
    /// <inheritdoc/>
    public class ServerDataCollector : IServerDataCollector
    {
        private readonly ILogger _logger;
        private readonly IManager _manager;
        private readonly IDatabaseContextFactory _contextFactory;
        private readonly ApplicationConfiguration _appConfig;

        private bool _inProgress;
        private TimeSpan _period;

        // Serializes GetOrCreateMap across all servers in a single collection tick so that
        // two servers discovering the same new map cannot both insert an EFMaps row for it.
        // Contention is negligible — collection runs on a long interval, serving ~1 call
        // per server per tick, and EFMaps reads/writes are cheap.
        private readonly SemaphoreSlim _getOrCreateMapLock = new(1, 1);

        public ServerDataCollector(ILogger<ServerDataCollector> logger, ApplicationConfiguration appConfig,
            IManager manager, IDatabaseContextFactory contextFactory)
        {
            _logger = logger;
            _appConfig = appConfig;
            _manager = manager;
            _contextFactory = contextFactory;

            IManagementEventSubscriptions.ClientStateAuthorized += SaveConnectionInfo;
            IManagementEventSubscriptions.ClientStateDisposed += SaveConnectionInfo;
            IManagementEventSubscriptions.ClientMoved += SaveMoveInfo;
        }

        public async Task BeginCollectionAsync(TimeSpan? period = null, CancellationToken cancellationToken = default)
        {
            if (_inProgress)
            {
                throw new InvalidOperationException($"{nameof(ServerDataCollector)} is already collecting data");
            }

            _logger.LogDebug("Initializing data collection with {Name}", nameof(ServerDataCollector));
            _inProgress = true;
            _period = period ?? (Utilities.IsDevelopment
                ? TimeSpan.FromMinutes(1)
                : _appConfig.ServerDataCollectionInterval);

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_period, cancellationToken);
                    _logger.LogDebug("{Name} is collecting server data", nameof(ServerDataCollector));

                    var data = await BuildCollectionData(cancellationToken);
                    await SaveData(data, cancellationToken);
                }
                catch (TaskCanceledException)
                {
                    _logger.LogInformation("Shutdown requested for {Name}", nameof(ServerDataCollector));
                    return;
                }

                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unexpected error encountered collecting server data for {Name}",
                        nameof(ServerDataCollector));
                }
            }
        }

        private async Task<IEnumerable<EFServerSnapshot>> BuildCollectionData(CancellationToken token)
        {
            var data = await Task.WhenAll(_manager.GetServers()
                .Select(async server => new EFServerSnapshot
                {
                    CapturedAt = DateTime.UtcNow,
                    PeriodBlock = (int) (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalMinutes,
                    ServerId = await server.GetIdForServer(),
                    MapId = await GetOrCreateMap(server.CurrentMap.Name, (Reference.Game) server.GameName, token),
                    ClientCount = server.ClientNum,
                    ConnectionInterrupted = server.Throttled || server.IsErrorState,
                }));

            return data;
        }

        private async Task<int> GetOrCreateMap(string mapName, Reference.Game game, CancellationToken token)
        {
            await _getOrCreateMapLock.WaitAsync(token);
            try
            {
                await using var context = _contextFactory.CreateContext();
                var existingMap = await context.Maps
                    .FirstOrDefaultAsync(map => map.Name == mapName && map.Game == game, token);

                if (existingMap != null)
                {
                    return existingMap.MapId;
                }

                var newMap = new EFMap
                {
                    Name = mapName,
                    Game = game
                };

                context.Maps.Add(newMap);
                await context.SaveChangesAsync(token);
                return newMap.MapId;
            }
            finally
            {
                _getOrCreateMapLock.Release();
            }
        }

        private async Task SaveData(IEnumerable<EFServerSnapshot> snapshots, CancellationToken token)
        {
            await using var context = _contextFactory.CreateContext();
            context.ServerSnapshots.AddRange(snapshots);
            await context.SaveChangesAsync(token);
        }

        private Task SaveConnectionInfo(ClientStateEvent stateEvent, CancellationToken token) =>
            SaveConnections(stateEvent, (stateEvent.Client, stateEvent is ClientStateAuthorizeEvent
                ? Reference.ConnectionType.Connect
                : Reference.ConnectionType.Disconnect));

        /// <summary>
        /// The history has the time on each server, so a move ends one entry and starts another. If they were not
        /// authorized before the move there is none to end, and the other one starts when they are
        /// </summary>
        private Task SaveMoveInfo(ClientMoveEvent moveEvent, CancellationToken token) =>
            moveEvent.Move.PreviousClient is { IsAuthorized: true } previous
                ? SaveConnections(moveEvent, (previous, Reference.ConnectionType.Disconnect), (moveEvent.Client, Reference.ConnectionType.Connect))
                : Task.CompletedTask;

        /// <summary>
        /// They have the time of what happened. Events are handled side by side, so whoever leaves right after a move could
        /// be saved as gone before they came
        /// </summary>
        private async Task SaveConnections(CoreEvent happened, params (SharedLibraryCore.Database.Models.EFClient Client, Reference.ConnectionType Type)[] connections)
        {
            await using var context = _contextFactory.CreateContext(enableTracking: false);
            var time = happened.CreatedAt.UtcDateTime;

            foreach (var (client, type) in connections)
            {
                context.ConnectionHistory.Add(new EFClientConnectionHistory
                {
                    ClientId = client.ClientId,
                    ServerId = await client.CurrentServer.GetIdForServer(),
                    ConnectionType = type,
                    CreatedDateTime = time
                });
                time = time.AddMicroseconds(1); // databases keep no more than that
            }

            await context.SaveChangesAsync();
        }
    }
}
