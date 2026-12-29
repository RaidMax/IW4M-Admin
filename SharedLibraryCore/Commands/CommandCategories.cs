namespace SharedLibraryCore.Commands;

/// <summary>
///     Categories that the help command sorts commands by. Plugins can have others of their own.
///     A command without one is listed under <see cref="Other" />
/// </summary>
public static class CommandCategories
{
    public const string Info = nameof(Info);
    public const string Chat = nameof(Chat);
    public const string Players = nameof(Players);
    public const string Punish = nameof(Punish);
    public const string Server = nameof(Server);
    public const string Fun = nameof(Fun);
    public const string Zombies = nameof(Zombies);
    public const string Ranks = nameof(Ranks);
    public const string Manage = nameof(Manage);
    public const string Other = nameof(Other);
}
