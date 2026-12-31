using System.Globalization;
using Microsoft.AspNetCore.Components;
using SharedLibraryCore;
using SharedLibraryCore.Dtos;

namespace WebfrontCore.Components.Features.Clients.Statistics;

/// <summary>
/// The performance buckets and servers that the side menus of the statistics pages list
/// </summary>
public static class StatsMenu
{
    /// <summary>
    /// The buckets the servers are in, in alphabetical order
    /// </summary>
    public static List<string> GetBuckets(IEnumerable<ServerInfo> servers) => servers
        .Select(server => server.PerformanceBucket)
        .Where(bucket => !string.IsNullOrEmpty(bucket))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public static string GetBucketTitle(string bucket) =>
        CultureInfo.CurrentCulture.TextInfo.ToTitleCase(bucket.ToLower());

    /// <summary>
    /// Builds the links to each bucket, and to the servers grouped by game
    /// </summary>
    /// <param name="navigation">Builds the addresses</param>
    /// <param name="page">Path of the page the links lead to</param>
    /// <param name="servers">All servers</param>
    /// <param name="categoryTitle">Header above the buckets</param>
    /// <param name="activeBucket">The bucket to highlight</param>
    /// <param name="activeServer">Endpoint of the server to highlight</param>
    /// <param name="bucketFilter">Lists only the servers of this bucket</param>
    public static List<SideContextMenuItem> BuildItems(NavigationManager navigation, string page,
        IReadOnlyCollection<ServerInfo> servers, string categoryTitle, string? activeBucket, string? activeServer,
        string? bucketFilter)
    {
        var items = new List<SideContextMenuItem>();
        var buckets = GetBuckets(servers);

        if (buckets.Count > 0)
        {
            items.Add(new SideContextMenuItem { IsSectionHeader = true, Title = categoryTitle });
            items.AddRange(buckets.Select(bucket => new SideContextMenuItem
            {
                IsLink = true,
                Reference = GetReference("category", bucket),
                Title = GetBucketTitle(bucket),
                IsActive = IsSameBucket(activeBucket, bucket),
                Meta = servers.First(server => IsSameBucket(server.PerformanceBucket, bucket)).Game.ToString()
            }));
        }

        items.AddRange(servers
            .Where(server => bucketFilter is null || IsSameBucket(server.PerformanceBucket, bucketFilter))
            .Select(server => new SideContextMenuItem
            {
                IsLink = true,
                Reference = GetReference("serverId", server.Endpoint),
                Title = server.Name.StripColors(),
                IsActive = activeServer == server.Endpoint,
                Meta = server.Game.ToString(),
                IsCollapse = true
            }));

        return items;

        string GetReference(string parameter, string value) =>
            navigation.GetUriWithQueryParameters(page, new Dictionary<string, object?> { [parameter] = value });
    }

    private static bool IsSameBucket(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
