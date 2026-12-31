namespace SharedLibraryCore.Events.Game.GameScript.Zombie;

/// <summary>
/// The power was turned on or off. <see cref="Origin"/> is null if no player did it, like when the TranZit bus loses it
/// </summary>
public class PowerStateChangeGameEvent : GameEventV2
{
    public PowerState State { get; init; }
    public PowerSource Source { get; init; }
}

public enum PowerState
{
    On = 0,
    Off = 1
}

public enum PowerSource
{
    /// <summary>Game/world flipped power state without a player triggering it.</summary>
    World = 0,
    /// <summary>Player flipped the switch / repaired the pylon. <see cref="GameEventV2.Origin"/> is set.</summary>
    Player = 1
}
