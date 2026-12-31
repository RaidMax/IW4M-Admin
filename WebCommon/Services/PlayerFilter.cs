namespace WebCommon.Services;

/// <summary>
/// Lets a slot widget choose which players the list beside it shows. The host owns one per list and asks it on
/// every render, so what a widget selects by may change by itself, such as where players are.
/// </summary>
/// <param name="changed">Renders the list again.</param>
public sealed class PlayerFilter(Action changed)
{
    private Func<int, bool>? _includes;

    /// <summary>What the widget calls its selection, or null while everyone is shown.</summary>
    public string? Selected { get; private set; }

    /// <summary>Whether to show the player with this client id.</summary>
    public bool Includes(int clientId) => _includes?.Invoke(clientId) ?? true;

    /// <summary>Shows only some of the players.</summary>
    public void Select(string selection, Func<int, bool> includes)
    {
        Selected = selection;
        _includes = includes;
        changed();
    }

    /// <summary>Shows everyone.</summary>
    public void Clear()
    {
        if (Selected is null)
        {
            return;
        }

        Selected = null;
        _includes = null;
        changed();
    }
}
