using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Models;
using Data.Models.Client;
using Data.Models.Client.Stats;
using IW4MAdmin.Plugins.Stats;
using IW4MAdmin.Plugins.Stats.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Dtos;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using Stats.Config;
using Stats.Dtos;

namespace Stats.Helpers
{
    public class AdvancedClientStatsResourceQueryHelper(
        ILogger<AdvancedClientStatsResourceQueryHelper> logger,
        IDatabaseContextFactory contextFactory,
        IManager manager,
        DefaultSettings defaultSettings,
        IServerDataViewer serverDataViewer,
        StatManager statManager
    )
        : IResourceQueryHelper<StatsInfoRequest, AdvancedStatsInfo>,
            IResourceQueryHelper<ClientRankingInfoRequest, ClientRankingInfo>
    {
        private readonly Microsoft.Extensions.Logging.ILogger _logger = logger;

        public async Task<ResourceQueryHelperResult<AdvancedStatsInfo>> QueryResource(StatsInfoRequest query)
        {
            await using var context = contextFactory.CreateContext(enableTracking: false);

            long? serverId = null;

            if (!string.IsNullOrEmpty(query.ServerEndpoint))
            {
                serverId = (await context.Servers
                        .Select(server => new { server.EndPoint, server.Id })
                        .FirstOrDefaultAsync(server => server.EndPoint == query.ServerEndpoint))
                    ?.Id;
            }

            var bucketConfig = await statManager.GetBucketConfig(serverId, query.PerformanceBucketCode);
            var categoryScope = serverId == null && !string.IsNullOrEmpty(query.PerformanceBucketCode);

            var clientInfo = await context.Clients.Select(client => new
            {
                client.ClientId,
                client.CurrentAlias.Name,
                client.Level,
                client.GameName
            }).FirstOrDefaultAsync(client => client.ClientId == query.ClientId);

            if (clientInfo == null)
            {
                return new ResourceQueryHelperResult<AdvancedStatsInfo>();
            }

            var iqHitStats = context.Set<EFClientHitStatistic>()
                .Where(stat => stat.ClientId == query.ClientId);

            // Default-bucket queries must include rows whose server FK is still
            // NULL — communities upgrading to the bucket-aware build start with
            // every server unbacked-filled (PerformanceBucketCode null in
            // IW4MAdminSettings means the implicit default pool), and we cannot
            // require an O(N rows) backfill of EFClientHitStatistics on first
            // start. Without the OR-NULL clause the per-client hit-stats page
            // would return zero rows for the default bucket on a fresh upgrade.
            var hitStatsBucketIsDefault = PerformanceBucketCodes.IsDefault(bucketConfig.Code);
            // DB stores Code lower-cased (the writer in IW4MServer normalises on insert)
            // — defence-in-depth normalise here so a capitalised bucket code from the
            // request can't silently filter to zero rows.
            var normalizedHitStatsBucket = bucketConfig.Code;
            iqHitStats = categoryScope
                ? iqHitStats.Where(stat => stat.ServerId != null &&
                                          (stat.Server.PerformanceBucket.Code == normalizedHitStatsBucket
                                           || (hitStatsBucketIsDefault && stat.Server.PerformanceBucketId == null)))
                : iqHitStats.Where(stat => stat.ServerId == serverId);

            var hitStats = await iqHitStats
                .Select(stat => new HitStatProjection
                {
                    HitLocationId = stat.HitLocationId,
                    HitLocationName = stat.HitLocation != null ? stat.HitLocation.Name : null,
                    WeaponId = stat.WeaponId,
                    WeaponName = stat.Weapon != null ? stat.Weapon.Name : null,
                    MeansOfDeathId = stat.MeansOfDeathId,
                    MeansOfDeathName = stat.MeansOfDeath != null ? stat.MeansOfDeath.Name : null,
                    WeaponAttachmentComboId = stat.WeaponAttachmentComboId,
                    Attachment1Name = stat.WeaponAttachmentCombo != null
                        ? stat.WeaponAttachmentCombo.Attachment1.Name
                        : null,
                    Attachment2Name =
                        stat.WeaponAttachmentCombo != null && stat.WeaponAttachmentCombo.Attachment2 != null
                            ? stat.WeaponAttachmentCombo.Attachment2.Name
                            : null,
                    Attachment3Name =
                        stat.WeaponAttachmentCombo != null && stat.WeaponAttachmentCombo.Attachment3 != null
                            ? stat.WeaponAttachmentCombo.Attachment3.Name
                            : null,
                    ServerId = stat.ServerId,
                    KillCount = stat.KillCount,
                    DeathCount = stat.DeathCount,
                    HitCount = stat.HitCount,
                    DamageInflicted = stat.DamageInflicted,
                    Score = stat.Score,
                    UsageSeconds = stat.UsageSeconds,
                    GameName = stat.Weapon != null ? stat.Weapon.Game : null
                })
                .ToListAsync();

            // Same NULL-FK tolerance as the hit-stats query above: the per-client
            // ranking-history graph for the default bucket must surface legacy
            // rows whose PerformanceBucketId was never written (which is every
            // ranking-history row for any server the operator hasn't manually
            // tagged with a PerformanceBucketCode).
            var ratingsBucketIsDefault = PerformanceBucketCodes.IsDefault(bucketConfig.Code);
            var normalizedRatingsBucket = bucketConfig.Code;
            var ratings = await context.Set<EFClientRankingHistory>()
                .Where(r => r.ClientId == clientInfo.ClientId)
                .Where(r => r.ServerId == serverId)
                .Where(r => r.Ranking != null)
                .Where(r => r.PerformanceBucket.Code == normalizedRatingsBucket
                            || (ratingsBucketIsDefault && r.PerformanceBucketId == null))
                .OrderByDescending(r => r.CreatedDateTime)
                .Take(100)
                .Select(r => new StatManager.RankingSnapshot
                {
                    Newest = r.Newest,
                    PerformanceMetric = r.PerformanceMetric,
                    ZScore = r.ZScore,
                    CreatedDateTime = r.CreatedDateTime,
                    Ranking = r.Ranking
                })
                .ToListAsync();
            var rate = await statManager.GetRatingScale(context, bucketConfig, serverId);
            foreach (var rating in ratings)
            {
                rating.PerformanceMetric = rate(rating.ZScore, rating.PerformanceMetric);
            }

            var legacyStats = await context.Set<EFClientStatistics>()
                .Where(stat => stat.ClientId == query.ClientId)
                .Where(stat => serverId == null || stat.ServerId == serverId)
                .Where(stat => !categoryScope || stat.Server.PerformanceBucket.Code == bucketConfig.Code
                               || (hitStatsBucketIsDefault && stat.Server.PerformanceBucketId == null))
                .Select(stat => new { stat.ServerId, stat.Skill, stat.EloRating, stat.SPM, stat.TimePlayed })
                .ToListAsync();

            var rankingInfo = (await QueryResource(new ClientRankingInfoRequest
            {
                ClientId = query.ClientId,
                ServerEndpoint = query.ServerEndpoint,
                PerformanceBucketCode = query.PerformanceBucketCode
            })).Results.First();

            var mostRecentRanking = ratings.FirstOrDefault(ranking => ranking.Newest);
            var ranking = mostRecentRanking?.Ranking + 1;

            if (mostRecentRanking != null && mostRecentRanking.CreatedDateTime < DateTime.UtcNow - bucketConfig.RankingExpiration)
            {
                ranking = 0;
            }

            if (clientInfo.Level == EFClient.Permission.Banned)
            {
                ranking = null;
            }

            // Single-pass categorization using projection results
            var aggregates = new List<HitStatProjection>();
            var byHitLocation = new List<HitStatProjection>();
            var byWeapon = new List<HitStatProjection>();

            // Keys for special stats
            const string headshotKey = "MOD_HEAD_SHOT";
            const string headshotKey2 = "headshot";
            const string meleeKey = "MOD_MELEE";
            var suicideKeys = new[] { "MOD_SUICIDE", "MOD_FALLING" };

            int? headshots = null;
            int? meleeKills = null;
            int? suicides = null;
            long? score = null;
            var hasPerServerData = false;

            foreach (var hit in hitStats)
            {
                hasPerServerData = true;

                // Accumulate per-server special stats
                if (hit.MeansOfDeathName == headshotKey || hit.HitLocationName == headshotKey2)
                {
                    headshots = (headshots ?? 0) + hit.HitCount;
                }

                if (hit.MeansOfDeathName == meleeKey)
                {
                    meleeKills = (meleeKills ?? 0) + hit.KillCount;
                }

                if (suicideKeys.Contains(hit.MeansOfDeathName ?? ""))
                {
                    suicides = (suicides ?? 0) + hit.KillCount;
                }

                // Check for aggregate record
                if (hit.HitLocationId == null && (categoryScope || hit.ServerId == serverId) &&
                    hit.WeaponId == null && hit.MeansOfDeathId == null)
                {
                    aggregates.Add(hit);
                    score = (score ?? 0) + (hit.Score ?? 0);
                }

                // Categorize by hit location (no weapon, no attachment combo)
                if (hit is { HitLocationId: not null, WeaponId: null, WeaponAttachmentComboId: null })
                {
                    byHitLocation.Add(hit);
                }

                // Categorize by weapon (no hit location)
                if (hit.HitLocationId == null && hit.WeaponId != null)
                {
                    byWeapon.Add(hit);
                }
            }

            byWeapon = byWeapon.GroupBy(hit => new { hit.WeaponId, hit.WeaponAttachmentComboId })
                .Select(group => SumHits(group)).ToList();
            byHitLocation = byHitLocation.GroupBy(hit => hit.HitLocationId)
                .Select(group => SumHits(group)).ToList();

            // Process weapons: group by weapon, find most used attachment
            var topWeapons = byWeapon
                .Where(hit => hit.DamageInflicted > 0 || hit is { DamageInflicted: 0, HitCount: > 0 })
                .GroupBy(hit => hit.WeaponId)
                .Select(group =>
                {
                    var primary = group.FirstOrDefault(hit => hit.WeaponAttachmentComboId == null) ?? group.First();
                    var mostUsedAttachment = group
                        .Where(g => g.WeaponAttachmentComboId != null)
                        .OrderByDescending(g => g.DamageInflicted)
                        .FirstOrDefault();

                    return new WeaponStats
                    {
                        Name = GetWeaponNameForHit(primary),
                        AttachmentName = mostUsedAttachment != null
                            ? BuildAttachmentNameFromProjection(mostUsedAttachment)
                            : null,
                        Kills = primary.KillCount,
                        Hits = primary.HitCount,
                        Damage = primary.DamageInflicted,
                        UsageSeconds = primary.UsageSeconds
                    };
                })
                .OrderByDescending(w => w.Kills)
                .ToList();

            // Process hit locations: filter, sort, limit to 5
            var filteredHitLocations = byHitLocation
                .Where(hit => hit.HitCount > 0)
                .Where(hit => hit.HitLocationName != "none")
                .Where(hit => hit.HitLocationName != "neck")
                .OrderByDescending(hit => hit.HitCount)
                .ThenBy(hit => hit.HitLocationId)
                .ToList();

            var totalHits = filteredHitLocations.Sum(h => h.HitCount);
            var topHitLocations = filteredHitLocations
                .Select(hit => new HitLocationStats
                {
                    Name = defaultSettings.GameStrings.GetStringForGame(hit.HitLocationName ?? "Unknown",
                        hit.GameName ?? Reference.Game.IW4),
                    InternalName = hit.HitLocationName ?? "unknown",
                    Hits = hit.HitCount,
                    Damage = hit.DamageInflicted,
                    Percentage = totalHits > 0 ? (float)hit.HitCount / totalHits : 0
                })
                .ToList();

            // Process performance history
            var performanceHistory = ratings
                .OrderBy(r => r.CreatedDateTime)
                .Select(r => new PerformanceHistory
                {
                    Performance = r.PerformanceMetric,
                    OccurredAt = r.CreatedDateTime
                })
                .ToList();

            // Add current performance if different from most recent
            var performance = mostRecentRanking?.PerformanceMetric;
            if (performance != null && performance != ratings.FirstOrDefault()?.PerformanceMetric)
            {
                performanceHistory.Add(new PerformanceHistory
                {
                    Performance = performance.Value,
                    OccurredAt = ratings.FirstOrDefault()?.CreatedDateTime ?? DateTime.UtcNow
                });
            }

            // Extract legacy stats values - compute weighted averages manually since we have projection
            var serverLegacyStat = legacyStats.FirstOrDefault(stat => stat.ServerId == serverId);
            string? skill, elo, spm;

            if (serverId != null)
            {
                skill = serverLegacyStat?.Skill.ToNumericalString();
                elo = serverLegacyStat?.EloRating.ToNumericalString();
                spm = serverLegacyStat?.SPM.ToNumericalString();
            }
            else
            {
                // Weighted average by playtime
                var totalPlaytime = legacyStats.Sum(s => s.TimePlayed);
                if (totalPlaytime > 0)
                {
                    skill = legacyStats.Sum(s => s.Skill * s.TimePlayed / totalPlaytime).ToNumericalString();
                    elo = legacyStats.Sum(s => s.EloRating * s.TimePlayed / totalPlaytime).ToNumericalString();
                    spm = legacyStats.Sum(s => s.SPM * s.TimePlayed / totalPlaytime).ToNumericalString();
                }
                else
                {
                    skill = null;
                    elo = null;
                    spm = null;
                }
            }

            // Compute KDR
            var kills = aggregates.Sum(hit => hit.KillCount);
            var deaths = aggregates.Sum(hit => hit.DeathCount);
            var kdr = deaths > 0
                ? Math.Round(kills / (float)deaths, 2).ToString(Utilities.CurrentLocalization.Culture)
                : null;

            // Unique weapons count
            var uniqueWeapons = hasPerServerData
                ? (int?)byWeapon.Where(w => w.DamageInflicted > 0).GroupBy(w => w.WeaponId).Count()
                : null;

            // Active time
            var activeTime = topWeapons.Count != 0
                ? TimeSpan.FromSeconds(topWeapons.Sum(w => w.UsageSeconds ?? 0))
                : (TimeSpan?)null;

            var hitInfo = new AdvancedStatsInfo
            {
                // Identity
                ServerId = serverId,
                ServerEndpoint = query.ServerEndpoint,
                ClientName = clientInfo.Name,
                ClientId = clientInfo.ClientId,
                Level = clientInfo.Level,

                // Ranking
                Performance = performance,
                ZScore = mostRecentRanking?.ZScore,
                Rating = mostRecentRanking?.PerformanceMetric,
                Ranking = ranking,
                TotalRankedClients = rankingInfo.TotalRankedClients,
                PerformanceBucket = rankingInfo.PerformanceBucket,

                // Aggregate stats
                Kills = kills,
                Deaths = deaths,
                Kdr = kdr,
                TotalDamage = SumDamage(aggregates),
                Score = hasPerServerData ? score : null,
                Headshots = headshots,
                MeleeKills = meleeKills,
                Suicides = suicides,
                UniqueWeapons = uniqueWeapons,
                ActiveTime = activeTime,

                // Legacy stats
                Skill = skill,
                Elo = elo,
                Spm = spm,

                // Pre-processed lists
                Servers = manager.GetServers()
                    .Select(server => new ServerInfo
                    {
                        Name = server.Hostname,
                        IPAddress = server.ListenAddress,
                        Port = server.ListenPort,
                        Game = (Reference.Game)server.GameName,
                        PerformanceBucket = PerformanceBucketCodes.Normalize(server.PerformanceCode)
                    })
                    .Where(server => server.Game == clientInfo.GameName)
                    .ToList(),
                TopWeapons = topWeapons,
                TopHitLocations = topHitLocations,
                PerformanceHistory = performanceHistory
            };

            return new ResourceQueryHelperResult<AdvancedStatsInfo>
            {
                Results = [hitInfo]
            };
        }

        // Sum(int) throws on overflow, and zombie damage across a bucket can get there.
        private static int SumDamage(IEnumerable<HitStatProjection> hits) =>
            (int)Math.Min(int.MaxValue, hits.Sum(hit => (long)hit.DamageInflicted));

        private static HitStatProjection SumHits(IEnumerable<HitStatProjection> values)
        {
            var rows = values.ToList();
            var result = rows[0];
            // Projection instances are detached and private to this query.
            result.KillCount = rows.Sum(hit => hit.KillCount);
            result.DeathCount = rows.Sum(hit => hit.DeathCount);
            result.HitCount = rows.Sum(hit => hit.HitCount);
            result.DamageInflicted = SumDamage(rows);
            result.Score = rows.Sum(hit => hit.Score);
            result.UsageSeconds = rows.Sum(hit => hit.UsageSeconds);
            return result;
        }

        private string? BuildAttachmentNameFromProjection(HitStatProjection? proj)
        {
            if (proj == null)
                return null;
            var parts = new[]
                {
                    defaultSettings.GameStrings.GetStringForGame(proj.Attachment1Name),
                    defaultSettings.GameStrings.GetStringForGame(proj.Attachment2Name),
                    defaultSettings.GameStrings.GetStringForGame(proj.Attachment3Name)
                }
                .Where(p => !string.IsNullOrWhiteSpace(p));
            return string.Join(" + ", parts);
        }

        private string GetWeaponNameForHit(HitStatProjection? proj)
        {
            if (proj is null)
            {
                return "Unknown";
            }

            var rebuiltName = RebuildWeaponName(proj);
            var name = defaultSettings.GameStrings.GetStringForGame(rebuiltName, proj.GameName);
            return !rebuiltName.Equals(name, StringComparison.InvariantCultureIgnoreCase)
                ? name
                : defaultSettings.GameStrings.GetStringForGame(proj.WeaponName, proj.GameName);
        }

        private static string RebuildWeaponName(HitStatProjection? proj)
        {
            return proj is null
                ? "Unknown"
                : $"{proj.WeaponName}{string.Join("_", proj.Attachment1Name, proj.Attachment2Name, proj.Attachment3Name)}";
        }

        public static Expression<Func<EFClientStatistics, bool>> GetRankingFunc(int minPlayTime, TimeSpan expiration, double? zScore = null,
            long? serverId = null)
        {
            var oldestStat = DateTime.UtcNow.Subtract(expiration);
            return stats => (serverId == null || stats.ServerId == serverId) &&
                            stats.UpdatedAt >= oldestStat &&
                            stats.Client.Level != EFClient.Permission.Banned &&
                            stats.TimePlayed >= minPlayTime
                            && (zScore == null || stats.ZScore > zScore);
        }

        public async Task<ResourceQueryHelperResult<ClientRankingInfo>> QueryResource(ClientRankingInfoRequest query)
        {
            await using var context = contextFactory.CreateContext(enableTracking: false);

            long? serverId = null;

            if (!string.IsNullOrEmpty(query.ServerEndpoint))
            {
                serverId = await context.Servers.Where(server => server.EndPoint == query.ServerEndpoint)
                    .Select(server => (long?)server.ServerId).FirstOrDefaultAsync();
            }

            var bucketConfig = await statManager.GetBucketConfig(serverId, query.PerformanceBucketCode);
            var performanceBucketCode = bucketConfig.Code;
            var currentRanking = await statManager.GetClientOverallRanking(query.ClientId!.Value, serverId, performanceBucketCode);
            var totalRankedClients = await serverDataViewer.RankedClientsCountAsync(serverId, performanceBucketCode);

            return new ResourceQueryHelperResult<ClientRankingInfo>
            {
                Results = [new ClientRankingInfo(currentRanking, totalRankedClients, performanceBucketCode)]
            };
        }
    }
}
