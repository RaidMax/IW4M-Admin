using SharedLibraryCore.Helpers;

namespace SharedLibraryCore.Events.Management;

/// <summary>
/// A player has arrived on another server of their network
/// </summary>
public class ClientMoveEvent : ClientStateEvent
{
    public required ClientMove Move { get; init; }
}
