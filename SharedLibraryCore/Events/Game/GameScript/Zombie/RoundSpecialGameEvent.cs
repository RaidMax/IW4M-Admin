using Data.Models.Zombie;

namespace SharedLibraryCore.Events.Game.GameScript.Zombie;

/// <summary>
/// The next round is one in which something else replaces the regular zombies (e.g. dogs)
/// </summary>
public class RoundSpecialGameEvent : GameEventV2
{
    /// <summary>The round number this special-round designation applies to.</summary>
    public int RoundNumber { get; init; }

    /// <summary>
    /// Parsed special-round type. Null when the GSC emitted a token the parser
    /// doesn't yet recognise — handler treats unknown specials as no-op rather
    /// than crashing the event pipeline.
    /// </summary>
    public ZombieSpecialRoundType? SpecialType { get; init; }
}
