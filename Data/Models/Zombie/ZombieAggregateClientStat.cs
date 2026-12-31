using System.ComponentModel.DataAnnotations.Schema;
using Data.Models.Server;

namespace Data.Models.Zombie;

public class ZombieAggregateClientStat : ZombieClientStat
{
    public long? ServerId { get; set; }
    [ForeignKey(nameof(ServerId))]
    public EFServer Server { get; set; }

    #region Average

    public double AverageKillsPerDown { get; set; }
    public double AverageDowns { get; set; }
    public double AverageRevives { get; set; }
    public double HeadshotPercentage { get; set; }
    public double AlivePercentage { get; set; }
    public double AverageMelees { get; set; }
    public double AverageRoundReached { get; set; }
    public double AveragePoints { get; set; }
    public double AverageRelativeSpeed { get; set; } = 1.0;
    public double AverageSoloFactor { get; set; } = 1.0;

    #endregion

    #region Totals

    public int HighestRound { get; set; }
    public int TotalRoundsPlayed { get; set; }
    public int TotalMatchesPlayed { get; set; }
    public int TotalMatchesCompleted { get; set; }

    #endregion

    #region Skill

    // Totals over finished matches that Skill is worked out from. They come from the match replay
    // only, never from live events.

    /// <summary>
    /// Matches that count, each by the share of its rounds the player attended. Null until the row is
    /// first replayed, so an upgrade can tell "not worked out yet" from "nothing counts".
    /// </summary>
    public double? RatedMatches { get; set; }

    /// <summary>Sum of how each of those matches compares with others on its map and team size, 0 to 1.</summary>
    public double RatedStanding { get; set; }

    /// <summary>Downs in those matches, or deaths where a game ends without one.</summary>
    public int RatedFails { get; set; }

    /// <summary>What an average player would have for the same rounds.</summary>
    public double RatedFailsExpected { get; set; }

    #endregion
}
