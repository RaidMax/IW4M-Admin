namespace WebCommon.Services;

/// <summary>
/// Several monitored servers that belong together for players, and that the server list shows as one card.
/// They stay servers of their own everywhere else, with their own statistics and pages.
/// </summary>
public sealed record ServerGroup
{
    /// <summary>Stands for the group where a server id is asked for. Must not be the id of a server.</summary>
    public required string Id { get; init; }

    /// <summary>What the card is called.</summary>
    public required string Name { get; init; }

    /// <summary>Ids of the servers in the group.</summary>
    public required IReadOnlyCollection<string> ServerIds { get; init; }

    /// <summary>What the card shows where a server has its map and gametype.</summary>
    public string? DisplayMap { get; init; }
}

/// <summary>
/// Registered by a plugin (via <c>RegisterDependencies</c>) to group servers. Asked on every render, so groups may
/// come and go. A server can only be in one group: the first one that names it.
/// </summary>
public interface IServerGroupProvider
{
    IEnumerable<ServerGroup> GetGroups();
}
