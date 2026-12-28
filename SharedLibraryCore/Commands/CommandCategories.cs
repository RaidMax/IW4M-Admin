namespace SharedLibraryCore.Commands;

/// <summary>
///     Categories that the help command sorts commands by. Plugins can have others of their own.
///     A command without one is listed under <see cref="Other" />
/// </summary>
public static class CommandCategories
{
    public const string Info = "info";
    public const string Chat = "chat";
    public const string Players = "players";
    public const string Punish = "punish";
    public const string Server = "server";
    public const string Fun = "fun";
    public const string Zombies = "zombies";
    public const string Ranks = "ranks";
    public const string Manage = "manage";
    public const string Other = "other";
}
