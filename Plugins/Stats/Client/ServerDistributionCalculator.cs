using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Models.Client;
using Data.Models.Client.Stats;
using IW4MAdmin.Plugins.Stats;
using Microsoft.EntityFrameworkCore;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Helpers;
using Stats.Client.Abstractions;
using Stats.Config;
using Stats.Helpers;

namespace Stats.Client
{
    /// <summary>
    /// Works out how performance is distributed on each server and in each performance bucket, to rate players against it
    /// </summary>
    public class ServerDistributionCalculator(
        IDatabaseContextFactory contextFactory,
        IDataValueCache<EFClientStatistics, Dictionary<string, Extensions.LogParams>> distributionCache,
        IDataValueCache<EFClientStatistics, double> maxZScoreCache,
        StatsConfiguration config,
        ApplicationConfiguration appConfig)
        : IServerDistributionCalculator
    {
        private readonly ConcurrentDictionary<string, bool> _cachedMaxZScores = new();

        private const string DistributionCacheKey = nameof(DistributionCacheKey);
        private const string MaxZScoreCacheKey = nameof(MaxZScoreCacheKey);

        // Without its own settings a bucket follows the global minimum play time, as the ranking writer does.
        private PerformanceBucketConfiguration ResolveBucket(string code) =>
            config.PerformanceBuckets.FirstOrDefault(bucket =>
                string.Equals(bucket.Code, code, StringComparison.OrdinalIgnoreCase))
            ?? new PerformanceBucketConfiguration
            {
                ClientMinPlayTime = TimeSpan.FromSeconds(config.TopPlayersMinPlayTime)
            };

        public async Task Initialize()
        {
            distributionCache.SetCacheItem(async (set, token) =>
            {
                var distributions = new Dictionary<string, Extensions.LogParams>();

                var servers = await LoadServers();

                var iqPerformances = set
                    .Where(s => s.Skill > 0)
                    .Where(s => s.EloRating >= 0)
                    .Where(s => s.Client.Level != EFClient.Permission.Banned);

                foreach (var (serverId, performanceBucket) in servers)
                { 
                    // Same lookup as the bucket-level fit below: the DB code is lower-cased while
                    // the settings may not be, so an ordinal match silently fell back to defaults.
                    var normalizedBucket = PerformanceBucketCodes.Normalize(performanceBucket);
                    var bucketConfig = ResolveBucket(normalizedBucket);

                    var oldestPerf = DateTime.UtcNow - bucketConfig.RankingExpiration;
                    var performances = await iqPerformances.Where(s => s.ServerId == serverId)
                        .Where(s => s.TimePlayed >= bucketConfig.ClientMinPlayTime.TotalSeconds)
                        .Where(s => s.UpdatedAt >= oldestPerf)
                        .Select(s => s.EloRating * 1 / 3.0 + s.Skill * 2 / 3.0)
                        .ToListAsync(token);
                    
                    var distributionParams = performances.GenerateDistributionParameters();
                    distributions.Add(serverId.ToString(), distributionParams);
                }

                // Codes are stored in lower case, but can be written in any case or left out in the settings. Servers from
                // before there were buckets have none, and belong to the default one.
                foreach (var performanceBucket in BucketsOf(servers))
                {
                    var bucketConfig = ResolveBucket(performanceBucket);

                    var isDefaultBucket = PerformanceBucketCodes.IsDefault(performanceBucket);
                    var oldestPerf = DateTime.UtcNow - bucketConfig.RankingExpiration;
                    var performances = await iqPerformances
                        .Where(perf => perf.Server.PerformanceBucket.Code == performanceBucket
                                       || (isDefaultBucket && perf.Server.PerformanceBucketId == null))
                        .Where(perf => perf.TimePlayed >= bucketConfig.ClientMinPlayTime.TotalSeconds)
                        .Where(perf => perf.UpdatedAt >= oldestPerf)
                        .Where(perf => perf.Skill < 999999)
                        .Select(s => s.EloRating * 1 / 3.0 + s.Skill * 2 / 3.0)
                        .ToListAsync(token);
                    var distributionParams = performances.GenerateDistributionParameters();
                    distributions.Add(performanceBucket, distributionParams);
                }

                return distributions;
            }, DistributionCacheKey, Utilities.IsDevelopment ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(1));

            // The maxZScore cache must be seeded after the distribution cache because
            // its callback now reads from distributionCache to derive z-scores from the
            // bucket distribution (rather than from the per-server EFClientStatistics.ZScore
            // column — see callback comment for the full reasoning). Force the
            // distribution cache populated first so each maxZScore seed sees fresh data.
            await distributionCache.GetCacheItem(DistributionCacheKey, CancellationToken.None);

            // the highest z-score of a bucket comes from the distribution of the whole bucket. The scores stored for
            // each server are on different scales, and a server with few players can have extreme ones
            foreach (var performanceBucket in BucketsOf(await LoadServers()))
            {
                CacheMaxZScore(performanceBucket);
                await maxZScoreCache.GetCacheItem(MaxZScoreCacheKey, new[] { performanceBucket });
            }

            /*foreach (var serverId in _serverIds)
            {
                await using var ctx = _contextFactory.CreateContext(enableTracking: true);

                var a = await ctx.Set<EFClientStatistics>()
                    .Where(s => s.ServerId == serverId)
                    //.Where(s=> s.ClientId == 216105)
                    .Where(s => s.Skill > 0)
                    .Where(s => s.EloRating > 0)
                    .Where(s => s.Client.Level != EFClient.Permission.Banned)
                    .Where(s => s.TimePlayed >= 3600 * 3)
                    .Where(s => s.UpdatedAt >= Extensions.FifteenDaysAgo())
                    .ToListAsync();

                var b = a.Distinct();

                foreach (var item in b)
                {
                    await Plugin.Manager.UpdateHistoricalRanking(item.ClientId, item, item.ServerId);
                    //item.ZScore = await GetZScoreForServer(serverId, item.Performance);
                   //item.UpdatedAt = DateTime.UtcNow;
                }

                await ctx.SaveChangesAsync();
            }*/
        }

        /// <summary>The servers are read each time, as some can be added while IW4MAdmin runs</summary>
        private async Task<List<Tuple<long, string>>> LoadServers()
        {
            await using var context = contextFactory.CreateContext(false);
            return await context.Servers
                .Where(s => s.EndPoint != null && s.HostName != null)
                .Select(s => new Tuple<long, string>(s.ServerId, s.PerformanceBucket == null ? null : s.PerformanceBucket.Code))
                .ToListAsync();
        }

        /// <summary>Also those of servers that are not in the settings, as plugins can add servers themselves</summary>
        private IEnumerable<string> BucketsOf(IEnumerable<Tuple<long, string>> servers) =>
            (appConfig.Servers ?? []).Select(server => server.PerformanceBucketCode)
            .Concat(servers.Select(server => server.Item2))
            .Select(PerformanceBucketCodes.Normalize)
            .Distinct();

        private void CacheMaxZScore(string performanceBucket)
        {
            if (!_cachedMaxZScores.TryAdd(performanceBucket, true))
            {
                return;
            }

            maxZScoreCache.SetCacheItem(async (set, ids, token) =>
                {
                    var localPerformanceBucket = (string)ids.FirstOrDefault();
                    var isDefaultBucket = PerformanceBucketCodes.IsDefault(localPerformanceBucket);

                    // Resolve the same min-playtime / recency window the aggregate
                    // writer uses — keeps the cache and the write path consistent.
                    var bucketConfig = ResolveBucket(localPerformanceBucket);
                    var validPlayTime = (int)bucketConfig.ClientMinPlayTime.TotalSeconds;
                    var oldestStatWindow = bucketConfig.RankingExpiration;

                    var distributions = await distributionCache.GetCacheItem(DistributionCacheKey, token);
                    if (!distributions.TryGetValue(localPerformanceBucket, out var bucketDist) || bucketDist.Sigma == 0)
                    {
                        // No bucket distribution available (cold start or empty bucket).
                        // Leave max as 0; the rating writer treats max==0 as "not ready"
                        // and skips the aggregate insert until the next refresh. Rare
                        // and self-healing.
                        return 0.0;
                    }

                    var oldestUpdated = DateTime.UtcNow - oldestStatWindow;
                    var maxWeightedPerformance = await set
                        .Where(stat => stat.Skill > 0)
                        .Where(stat => stat.EloRating >= 0)
                        .Where(stat => stat.Skill < 999999)
                        .Where(stat => stat.Client.Level != EFClient.Permission.Banned)
                        .Where(stat => stat.TimePlayed >= validPlayTime)
                        .Where(stat => stat.UpdatedAt >= oldestUpdated)
                        .Where(stat => stat.Server.PerformanceBucket.Code == localPerformanceBucket
                                       || (isDefaultBucket && stat.Server.PerformanceBucketId == null))
                        .GroupBy(stat => stat.ClientId)
                        // Performance is [NotMapped] so we recompute the composite inline
                        // (same formula as the distribution fit and the aggregate writer's
                        // ranking comparison — three call sites must agree exactly).
                        .Select(g => g.Sum(s => (s.EloRating / 3.0 + s.Skill * 2.0 / 3.0) * s.TimePlayed)
                                     / g.Sum(s => s.TimePlayed))
                        .MaxAsync(p => (double?)p, token);

                    if (maxWeightedPerformance is null or <= 0)
                    {
                        return 0.0;
                    }

                    // Single transform to z-space via the bucket distribution. Negative
                    // z would mean every qualifying client is below the bucket mean —
                    // floor at 0 so the rating denominator stays sane.
                    var maxZ = (Math.Log(maxWeightedPerformance.Value) - bucketDist.Mean) / bucketDist.Sigma;
                    return Math.Max(0.0, maxZ);
                }, MaxZScoreCacheKey, new[] { performanceBucket },
                Utilities.IsDevelopment ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(30));
        }

        /// <summary>
        /// Converts a raw performance value into a Z-score using the cached log-normal distribution
        /// for the given server or bucket. Looks up server-specific params first, falls back to bucket-level.
        /// Returns 0 if no distribution data is available (e.g. too few players).
        /// </summary>
        public async Task<double> GetZScoreForServerOrBucket(double value, long? serverId = null,
            string performanceBucket = null)
        {
            if (serverId is null && performanceBucket is null)
            {
                return 0.0;
            }

            var serverParams = await distributionCache.GetCacheItem(DistributionCacheKey, new CancellationToken());
            Extensions.LogParams sdParams = null;

            if (serverId is not null && serverParams.TryGetValue(serverId.ToString(), out var sdParams1))
            {
                sdParams = sdParams1;
            }

            else if (performanceBucket is not null && serverParams.TryGetValue(performanceBucket, out var sdParams2))
            {
                sdParams = sdParams2;
            }

            if (sdParams is null || sdParams.Sigma == 0)
            {
                return 0.0;
            }

            value = Math.Max(1, value);

            var zScore = (Math.Log(value) - sdParams.Mean) / sdParams.Sigma;
            return zScore;
        }

        /// <summary>
        /// Normalizes a Z-score into a 0–1 performance rating by dividing by the max Z-score
        /// in the bucket. Returns null if no max is available (empty bucket or cache miss).
        /// </summary>
        public async Task<double?> GetRatingForZScore(double? value, string performanceBucket)
        {
            try
            {
                // Normalise so null/empty/"default" all hit the same cache entry as
                // the seed loop wrote. Pre-fix this used `?? string.Empty` while the
                // distribution-cache loop used `?? "null"` — three different fallbacks
                // for the same logical bucket meant a null caller never hit any seeded
                // entry and the writer aborted via the null-rating branch.
                var key = PerformanceBucketCodes.Normalize(performanceBucket);
                CacheMaxZScore(key); // that of a server added since the start is not there yet
                var maxZScore = await maxZScoreCache.GetCacheItem(MaxZScoreCacheKey, [key]);
                return maxZScore == 0 ? null : value.GetRatingForZScore(maxZScore);
            }
            catch (KeyNotFoundException)
            {
                return null;
            }
        }
    }
}
