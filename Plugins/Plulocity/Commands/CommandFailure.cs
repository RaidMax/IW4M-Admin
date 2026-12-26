using SharedLibraryCore;

namespace IW4MAdmin.Plugins.Plulocity.Commands;

internal static class CommandFailure
{
    /// <summary>Tells who ran the command why it did not work, and marks it as failed for the webfront</summary>
    public static void Fail(this GameEvent gameEvent, string message, string? reason = null)
    {
        gameEvent.FailReason = GameEvent.EventFailReason.Invalid;
        gameEvent.Origin.Tell(string.IsNullOrEmpty(reason) ? message : $"{message}: {reason}");
    }
}
