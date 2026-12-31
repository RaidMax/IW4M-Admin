using System.ComponentModel.DataAnnotations;

namespace Data.Models.Client.Stats;

/// <summary>
/// Groups servers so that different game modes (e.g. multiplayer and zombies) have rankings of their own
/// </summary>
public class EFPerformanceBucket
{
    [Key] public int PerformanceBucketId { get; set; }

    /// <summary>
    /// Identifier used in configuration and queries (e.g. "zombies"). Always stored in lower case,
    /// so normalize a code with <c>PerformanceBucketCodes.Normalize</c> before comparing it.
    /// </summary>
    [MaxLength(256)]
    public string Code { get; set; }

    /// <summary>
    /// Human-readable display name shown in the web UI and leaderboards.
    /// </summary>
    [MaxLength(256)]
    public string Name { get; set; }
}
