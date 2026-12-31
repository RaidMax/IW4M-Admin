using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Models;
using Data.Models.Client;
using Data.Models.Server;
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
        private readonly IMapRepository _mapRepository;
        private readonly ApplicationConfiguration _appConfig;

        private bool _inProgress;
        private TimeSpan _period;

        public ServerDataCollector(ILogger<ServerDataCollector> logger, ApplicationConfiguration appConfig,
            IManager manager, IDatabaseContextFactory contextFactory, IMapRepository mapRepository)
        {
            _logger = logger;
            _appConfig = appConfig;
            _manager = manager;
            _contextFactory = contextFactory;
            _mapRepository = mapRepository;

            IManagementEventSubscriptions.ClientStateAuthorized += SaveConnectionInfo;
            IManagementEventSubscriptions.ClientStateDisposed += SaveConnectionInfo;
            IManagementEventSubscriptions.ClientMoved += SaveMoveInfo;
        }

        /// <summary>
        /// The time between two snapshots of a server
        /// </summary>
        public static TimeSpan GetDefaultPeriod(ApplicationConfiguration appConfig) =>
            Utilities.IsDevelopment ? TimeSpan.FromMinutes(1) : appConfig.ServerDataCollectionInterval;

        public async Task BeginCollectionAsync(TimeSpan? period = null, CancellationToken cancellationToken = default)
        {
            if (_inProgress)
            {
                throw new InvalidOperationException($"{nameof(ServerDataCollector)} is already collecting data");
            }

            _logger.LogDebug("Initializing data collection with {Name}", nameof(ServerDataCollector));
            _inProgress = true;
            _period = period ?? GetDefaultPeriod(_appConfig);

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
                    MapId = await _mapRepository.GetOrCreateMapId(server.CurrentMap.Name, (Reference.Game) server.GameName, token),
                    ClientCount = server.ClientNum,
                    ConnectionInterrupted = server.Throttled || server.IsErrorState,
                }));

            return data;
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
