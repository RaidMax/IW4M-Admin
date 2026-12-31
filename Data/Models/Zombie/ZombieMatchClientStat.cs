using System.ComponentModel.DataAnnotations.Schema;

namespace Data.Models.Zombie;

public class ZombieMatchClientStat : ZombieClientStat
{
    public int? JoinedRound { get; set; }
    public int? LastRoundReached { get; set; }

    /// <summary>
    /// Someone who was already connected when the match began, but has not done anything in it yet.
    /// Not saved or counted as a match until they do
    /// </summary>
    [NotMapped] public bool IsTentative { get; set; }

    /// <summary>
    /// Number of rounds in this match where this player had at least one other tracked
    /// player alongside them. Computed in <c>FinalizePlayerCountAsync</c> after match end.
    /// Null on legacy rows that pre-date the badge feature.
    /// </summary>
    public int? AssistedRounds { get; set; }

    /// <summary>
    /// First round at which this player became "solo to the end" — every round from this
    /// number through the match's HighestRound was played alone. Null if the player was
    /// either solo throughout (no assistance ever) OR was assisted up to and including the
    /// final round. The "Solo from R&lt;N&gt;" badge uses this as both its trigger and its
    /// display value. Null on legacy rows.
    /// </summary>
    public int? SoloFromRound { get; set; }
}
