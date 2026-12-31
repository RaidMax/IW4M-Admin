using Data.Models.Client;

namespace SharedLibraryCore.Events.Game.GameScript.Zombie;

/// <summary>
/// A player took a gobble gum from a machine. <c>GSE;ZP;{player};gum;take;{bgbName};{cost}</c>
/// </summary>
public class GobbleGumTakenGameEvent : ClientGameEvent
{
    public EFClient Buyer => Origin;

    /// <summary>GSC bgb key, e.g. <c>zm_bgb_cache_back</c>.</summary>
    public string GumName { get; init; }

    /// <summary>
    /// Machine cost charged. Default 500 (base) or 3000 (Mega/Ultra rarity tiers
    /// — engine bumps <c>self.current_cost</c> accordingly).
    /// </summary>
    public int Cost { get; init; }
}
