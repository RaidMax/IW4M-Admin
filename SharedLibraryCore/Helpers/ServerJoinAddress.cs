namespace SharedLibraryCore.Helpers;

/// <summary>
/// Where players connect to a <see cref="ServerNetwork"/>, whose servers they cannot reach at the address those are monitored at
/// </summary>
/// <param name="Address">null finds the public address as for any other server</param>
/// <param name="Port">null if it is not known, so that no way to connect is offered rather than a wrong one</param>
public sealed record ServerJoinAddress(string Address, int? Port);
