namespace SharedLibraryCore.Events.Management;

public class ClientNameChangeEvent : ClientStateEvent
{
    public string OldName { get; init; }
    public string NewName { get; init; }
}
