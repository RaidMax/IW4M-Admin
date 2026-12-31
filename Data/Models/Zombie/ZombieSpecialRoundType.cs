namespace Data.Models.Zombie;

/// <summary>
/// Rounds in which something else replaces the regular zombies, so seconds per horde says nothing about them.
/// Bosses that come along with regular zombies don't count. The values are stored, so don't renumber them
/// </summary>
public enum ZombieSpecialRoundType
{
    /// <summary>Hellhound rounds — universal across T4/T5/T6/T7.</summary>
    Dog = 1,

    /// <summary>
    /// Space Monkey rounds — T5 Ascension and T7 Ascension (Chronicles).
    /// Shangri-La's GSC initialises the monkey_round flag too but the shipped
    /// game gates it to "never fires" / dead-path.
    /// </summary>
    Monkey = 2,

    /// <summary>Leaper rounds — T6 Die Rise only.</summary>
    Leaper = 3,

    /// <summary>Pentagon Thief rounds — T5 Five.</summary>
    Thief = 4,

    /// <summary>Parasite ("wasp") rounds — T7 Shadows of Evil and Revelations.</summary>
    Wasp = 5,

    /// <summary>Spider rounds — T7 Zetsubou No Shima and Revelations.</summary>
    Spider = 6,

    /// <summary>Three-robot rounds — T7 Origins-style maps.</summary>
    Robot = 7,

    /// <summary>Quad-squad rounds — T7 Kino der Toten (Chronicles).</summary>
    Quad = 8,

    /// <summary>Generic boss rounds — T7 Revelations boss encounter.</summary>
    Boss = 9,

    /// <summary>Easter-egg round — T7 Gorod Krovi.</summary>
    Ee = 10,

    /// <summary>Meatball ("raps") rounds — T7 Shadows of Evil.</summary>
    Raps = 11,

    /// <summary>Mangler ("raz") rounds — T7 Gorod Krovi.</summary>
    Raz = 12,

    /// <summary>Sentinel Drone rounds — T7 Gorod Krovi.</summary>
    Sentinel = 13,
}

public static class ZombieSpecialRoundTypeExtensions
{
    /// <summary>
    /// Maps a GSC wire token to its enum value. Returns null on unknown tokens
    /// so a future GSC type doesn't crash the parser before the C# side updates.
    /// </summary>
    public static ZombieSpecialRoundType? FromGsc(string token) => token switch
    {
        "dog" => ZombieSpecialRoundType.Dog,
        "monkey" => ZombieSpecialRoundType.Monkey,
        "leaper" => ZombieSpecialRoundType.Leaper,
        "thief" => ZombieSpecialRoundType.Thief,
        "wasp" => ZombieSpecialRoundType.Wasp,
        "spider" => ZombieSpecialRoundType.Spider,
        "robot" => ZombieSpecialRoundType.Robot,
        "quad" => ZombieSpecialRoundType.Quad,
        "boss" => ZombieSpecialRoundType.Boss,
        "ee" => ZombieSpecialRoundType.Ee,
        "raps" => ZombieSpecialRoundType.Raps,
        "raz" => ZombieSpecialRoundType.Raz,
        "sentinel" => ZombieSpecialRoundType.Sentinel,
        _ => null,
    };

    /// <summary>Inverse of <see cref="FromGsc"/> — used for UI lookups (translation
    /// keys, badge icons) keyed by the canonical lower-case token.</summary>
    public static string ToToken(this ZombieSpecialRoundType type) => type switch
    {
        ZombieSpecialRoundType.Dog => "dog",
        ZombieSpecialRoundType.Monkey => "monkey",
        ZombieSpecialRoundType.Leaper => "leaper",
        ZombieSpecialRoundType.Thief => "thief",
        ZombieSpecialRoundType.Wasp => "wasp",
        ZombieSpecialRoundType.Spider => "spider",
        ZombieSpecialRoundType.Robot => "robot",
        ZombieSpecialRoundType.Quad => "quad",
        ZombieSpecialRoundType.Boss => "boss",
        ZombieSpecialRoundType.Ee => "ee",
        ZombieSpecialRoundType.Raps => "raps",
        ZombieSpecialRoundType.Raz => "raz",
        ZombieSpecialRoundType.Sentinel => "sentinel",
        _ => string.Empty,
    };
}
