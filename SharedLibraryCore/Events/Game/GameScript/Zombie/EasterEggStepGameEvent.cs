namespace SharedLibraryCore.Events.Game.GameScript.Zombie;

/// <summary>
/// A step of an easter egg was done. Belongs to the whole team, and the game can report the same step twice
/// </summary>
public class EasterEggStepGameEvent : GameEventV2
{
    /// <summary>
    /// Globally-unique step identifier (e.g. <c>t4_vr_radio_1</c>). Format is
    /// <c>&lt;game&gt;_&lt;map_short&gt;_&lt;type&gt;_&lt;index&gt;</c>; the premium plugin's
    /// <c>MapEasterEggConfig</c> determines which keys are valid for which map.
    /// </summary>
    public string StepKey { get; init; } = string.Empty;
}
