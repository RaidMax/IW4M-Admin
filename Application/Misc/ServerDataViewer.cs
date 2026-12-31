using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Models;
using Data.Models.Client;
using Data.Models.Client.Stats;
using Data.Models.Server;
using IW4MAdmin.Plugins.Stats.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Dtos;
using SharedLibraryCore.Interfaces;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.Misc
{
    /// <inheritdoc/>
    public class ServerDataViewer : IServerDataViewer
    {
        private readonly ILogger _logger;
        private readonly IDataValueCache<EFServerSnapshot, (int?, DateTime?)> _snapshotCache;
        private readonly IDataValueCache<EFClient, (int, int)> _serverStatsCache;
        private readonly IDataValueCache<EFServerSnapshot, List<ClientHistoryInfo>> _clientHistoryCache;
        private readonly IDataValueCache<EFClientRankingHistory, int> _rankedClientsCache;
        private readonly StatManager _statManager;
        private readonly IDataValueCache<EFServerSnapshot, List<DailyClientCount>> _dailyClientCountCache;
        private readonly ApplicationConfiguration _appConfig;
        private readonly TimeProvider _timeProvider;

        private const int DailyPlaytimeDays = 30;

        private readonly TimeSpan? _cacheTimeSpan =
            Utilities.IsDevelopment ? TimeSpan.FromSeconds(30) : (TimeSpan?)TimeSpan.FromMinutes(10);

        public ServerDataViewer(ILogger<ServerDataViewer> logger, IDataValueCache<EFServerSnapshot, (int?, DateTime?)> snapshotCache,
            IDataValueCache<EFClient, (int, int)> serverStatsCache,
            IDataValueCache<EFServerSnapshot, List<ClientHistoryInfo>> clientHistoryCache,
            IDataValueCache<EFClientRankingHistory, int> rankedClientsCache, StatManager statManager,
            IDataValueCache<EFServerSnapshot, List<DailyClientCount>> dailyClientCountCache, ApplicationConfiguration appConfig,
            TimeProvider timeProvider)
        {
            _logger = logger;
            _snapshotCache = snapshotCache;
            _serverStatsCache = serverStatsCache;
            _clientHistoryCache = clientHistoryCache;
            _rankedClientsCache = rankedClientsCache;
            _statManager = statManager;
            _dailyClientCountCache = dailyClientCountCache;
            _appConfig = appConfig;
            _timeProvider = timeProvider;
        }

        public async Task<(int?, DateTime?)>
            MaxConcurrentClientsAsync(long? serverId = null, Reference.Game? gameCode = null, TimeSpan? overPeriod = null,
                CancellationToken token = default)
        {
            _snapshotCache.SetCacheItem(async (snapshots, idsList, cancellationToken) =>
            {
                Reference.Game? game = null;
                long? id = null;

                var ids = idsList.ToList();
                if (ids.Count is not 0)
                {
                    game = (Reference.Game?)ids.First();
                    id = (long?)ids.Last();
                }

                var oldestEntry = overPeriod.HasValue
                    ? DateTime.UtcNow - overPeriod.Value
                    : DateTime.UtcNow.AddDays(-1);

                int? maxClients;
                DateTime? maxClientsTime;

                if (id != null)
                {
                    var clients = await snapshots.Where(snapshot => snapshot.ServerId == id)
                        .Where(snapshot => game == null || snapshot.Server.GameName == game)
                        .Where(snapshot => snapshot.CapturedAt >= oldestEntry)
                        .OrderByDescending(snapshot => snapshot.ClientCount)
                        .Select(snapshot => new
                        {
                            snapshot.ClientCount,
                            snapshot.CapturedAt
                        })
                        .FirstOrDefaultAsync(cancellationToken);

                    maxClients = clients?.ClientCount;
                    maxClientsTime = clients?.CapturedAt;
                }

                else
                {
                    var clients = await snapshots.Where(snapshot => snapshot.CapturedAt >= oldestEntry)
                        .Where(snapshot => game == null || snapshot.Server.GameName == game)
                        .GroupBy(snapshot => snapshot.PeriodBlock)
                        .Select(grp => new
                        {
                            ClientCount = grp.Sum(snapshot => (int?)snapshot.ClientCount),
                            Time = grp.Max(snapshot => (DateTime?)snapshot.CapturedAt)
                        })
                        .OrderByDescending(snapshot => snapshot.ClientCount)
                        .FirstOrDefaultAsync(cancellationToken);

                    maxClients = clients?.ClientCount;
                    maxClientsTime = clients?.Time;
                }

                _logger.LogDebug("Max concurrent clients since {Start} is {Clients}", oldestEntry, maxClients);

                return (maxClients, maxClientsTime);
            }, nameof(MaxConcurrentClientsAsync), [gameCode, serverId], _cacheTimeSpan, true);

            try
            {
                return await _snapshotCache.GetCacheItem(nameof(MaxConcurrentClientsAsync), [gameCode, serverId], token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not retrieve data for {Name}", nameof(MaxConcurrentClientsAsync));
                return (null, null);
            }
        }

        public async Task<(int, int)> ClientCountsAsync(TimeSpan? overPeriod = null, Reference.Game? gameCode = null,
            CancellationToken token = default)
        {
            _serverStatsCache.SetCacheItem(async (set, ids, cancellationToken) =>
            {
                Reference.Game? game = null;

                if (ids.Any())
                {
                    game = (Reference.Game?)ids.First();
                }

                var count = await set.CountAsync(item => game == null || item.GameName == game,
                    cancellationToken);
                var startOfPeriod =
                    DateTime.UtcNow.AddHours(-overPeriod?.TotalHours ?? -24);
                var recentCount = await set.CountAsync(
                    client => (game == null || client.GameName == game) && client.LastConnection >= startOfPeriod,
                    cancellationToken);

                return (count, recentCount);
            }, nameof(_serverStatsCache), new object[] { gameCode }, _cacheTimeSpan, true);

            try
            {
                return await _serverStatsCache.GetCacheItem(nameof(_serverStatsCache), new object[] { gameCode }, token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not retrieve data for {Name}", nameof(ClientCountsAsync));
                return (0, 0);
            }
        }

        public async Task<IEnumerable<ClientHistoryInfo>> ClientHistoryAsync(TimeSpan? overPeriod = null, CancellationToken token = default)
        {
            _clientHistoryCache.SetCacheItem(async (set, cancellationToken) =>
            {
                var oldestEntry = overPeriod.HasValue
                    ? DateTime.UtcNow - overPeriod.Value
                    : DateTime.UtcNow.AddHours(-12);

                var history = await set.Where(snapshot => snapshot.CapturedAt >= oldestEntry)
                    .Select(snapshot =>
                        new
                        {
                            snapshot.ServerId,
                            snapshot.CapturedAt,
                            snapshot.ClientCount,
                            snapshot.ConnectionInterrupted,
                            MapName = snapshot.Map.Name,
                        })
                    .OrderBy(snapshot => snapshot.CapturedAt)
                    .ToListAsync(cancellationToken);

                return history.GroupBy(snapshot => snapshot.ServerId).Select(byServer => new ClientHistoryInfo
                {
                    ServerId = byServer.Key,
                    ClientCounts = byServer.Select(snapshot => new ClientCountSnapshot
                    {
                        Time = snapshot.CapturedAt, ClientCount = snapshot.ClientCount,
                        ConnectionInterrupted = snapshot.ConnectionInterrupted ?? false, Map = snapshot.MapName
                    }).ToList()
                }).ToList();
            }, nameof(_clientHistoryCache), TimeSpan.MaxValue);

            try
            {
                return await _clientHistoryCache.GetCacheItem(nameof(_clientHistoryCache), token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not retrieve data for {Name}", nameof(ClientHistoryAsync));
                return [];
            }
        }

        public async Task<int> RankedClientsCountAsync(long? serverId = null, string performanceBucketCode = null,
            CancellationToken token = default)
        {
            _rankedClientsCache.SetCacheItem(async (set, idsList, cancellationToken) =>
            {
                long? id = null;
                string bucket = null;

                var ids = idsList.ToList();
                if (ids.Count is not 0)
                {
                    id = (long?)ids.First();
                }

                if (ids.Count is 2)
                {
                    bucket = (string)ids.Last();
                }

                // GetTotalRankedPlayers resolves its own bucket config — no need to pre-fetch.
                // The prior .ContinueWith(...).Result pattern blocked sync-over-async and
                // orphaned the DbContext inside GetBucketConfig, leaking Npgsql connections.
                return await _statManager.GetTotalRankedPlayers(id, bucket);
            }, nameof(_rankedClientsCache), [serverId, performanceBucketCode], _cacheTimeSpan);

            try
            {
                return await _rankedClientsCache.GetCacheItem(nameof(_rankedClientsCache), [serverId, performanceBucketCode], token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not retrieve data for {Name}", nameof(RankedClientsCountAsync));
                return 0;
            }
        }

        public async Task<IReadOnlyList<TimeSpan>> DailyPlaytimeAsync(Reference.Game? gameCode = null, CancellationToken token = default)
        {
            // every game is read at once, so that a page for another one doesn't need another query
            _dailyClientCountCache.SetCacheItem(async (snapshots, cancellationToken) =>
            {
                var oldestDay = _timeProvider.GetUtcNow().UtcDateTime.Date.AddDays(1 - DailyPlaytimeDays);

                return await snapshots
                    .Where(snapshot => snapshot.CapturedAt >= oldestDay)
                    .GroupBy(snapshot => new { Day = snapshot.CapturedAt.Date, snapshot.Server.GameName })
                    .Select(grp => new DailyClientCount(grp.Key.Day, grp.Key.GameName, grp.Sum(snapshot => (long)snapshot.ClientCount)))
                    .ToListAsync(cancellationToken);
            }, nameof(_dailyClientCountCache), _cacheTimeSpan, true);

            List<DailyClientCount> counts = null;

            try
            {
                counts = await _dailyClientCountCache.GetCacheItem(nameof(_dailyClientCountCache), token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not retrieve data for {Name}", nameof(DailyPlaytimeAsync));
            }

            // everybody in a snapshot is taken to have played until the next one
            var period = ServerDataCollector.GetDefaultPeriod(_appConfig);
            var clientsByDay = (counts ?? [])
                .Where(count => gameCode is null || count.Game == gameCode)
                .ToLookup(count => count.Day, count => count.Clients);
            var today = _timeProvider.GetUtcNow().UtcDateTime.Date;

            return Enumerable.Range(1 - DailyPlaytimeDays, DailyPlaytimeDays)
                .Select(day => period * clientsByDay[today.AddDays(day)].Sum())
                .ToList();
        }

        /// <summary>
        /// The clients in all snapshots of a game's servers on one day, added up
        /// </summary>
        public record DailyClientCount(DateTime Day, Reference.Game? Game, long Clients);
    }
}
