#nullable enable
using SharedLibraryCore.Database.Models;

namespace SharedLibraryCore.Helpers;

/// <summary>
/// How a player came from one server of a network to another without connecting anew
/// </summary>
public sealed record ClientMove
{
    public required ServerNetwork Network { get; init; }
    public required ServerNetworkMember From { get; init; }
    public required ServerNetworkMember To { get; init; }

    /// <summary>If the network moved them because the server they were on went away</summary>
    public bool IsRescue { get; init; }

    /// <summary>
    /// The same player on the server they were on, to carry over what was known of them there. Null if IW4MAdmin did
    /// not see them there, or if the network is monitored as one server, where they stay the same client.
    /// </summary>
    public EFClient? PreviousClient { get; init; }
}
