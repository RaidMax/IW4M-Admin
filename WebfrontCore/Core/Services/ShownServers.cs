using SharedLibraryCore.Dtos;

namespace WebfrontCore.Core.Services;

/// <summary>
/// Keeps what a page shows up to date with the servers that are added and removed while it is open
/// </summary>
public static class ShownServers
{
    /// <summary>
    /// The servers to show now: the same list if none was added or removed, so that only a change costs more than
    /// comparing the ids
    /// </summary>
    public static async Task<List<ServerInfo>> FollowAsync(this List<ServerInfo> shown, IEnumerable<string> currentIds,
        Func<Task<List<ServerInfo>>> load) =>
        shown.Select(server => server.Id).ToHashSet().SetEquals(currentIds)
            ? shown
            : (await load()).InOrderOf(shown, server => server.Id).ToList();

    /// <summary>
    /// Leaves what is shown already in its order, with anything new after it. The manager sorts by players, so
    /// everything would move under the mouse otherwise.
    /// </summary>
    public static IEnumerable<T> InOrderOf<T, TKey>(this IEnumerable<T> items, IEnumerable<T> shown, Func<T, TKey> key)
    {
        var order = shown.Select(key).ToList();
        return items.OrderBy(item => order.IndexOf(key(item)) is var index and >= 0 ? index : int.MaxValue);
    }
}
