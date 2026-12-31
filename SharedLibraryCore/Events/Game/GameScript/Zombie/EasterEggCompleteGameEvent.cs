namespace SharedLibraryCore.Events.Game.GameScript.Zombie;

/// <summary>
/// The main easter egg of the map was completed. Raised once in a match, and for the whole team
/// </summary>
public class EasterEggCompleteGameEvent : GameEventV2
{
    /// <summary>The map's internal name (e.g. <c>zm_tomb</c> for Origins).</summary>
    public string MapName { get; init; } = string.Empty;
}
