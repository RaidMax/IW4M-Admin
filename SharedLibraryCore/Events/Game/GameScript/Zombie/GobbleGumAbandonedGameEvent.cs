using Data.Models.Client;

namespace SharedLibraryCore.Events.Game.GameScript.Zombie;

/// <summary>
/// A player paid for a gobble gum and did not take it. Not raised when the machine gives the points back.
/// <c>GSE;ZP;{player};gum;leave;{bgbName};{cost}</c>
/// </summary>
public class GobbleGumAbandonedGameEvent : ClientGameEvent
{
    public EFClient Buyer => Origin;

    /// <summary>GSC bgb key of the gum that was offered but not taken.</summary>
    public string GumName { get; init; }

    /// <summary>Cost the player forfeited.</summary>
    public int Cost { get; init; }
}
