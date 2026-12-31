using Data.Models;
using Microsoft.AspNetCore.Components;
using SharedLibraryCore.Dtos;
using WebfrontCore.Components.Features.Clients.Statistics;
using Xunit;

namespace Application.Tests.Webfront;

public class StatsMenuTests
{
    private static readonly ServerInfo[] Servers =
    [
        new() { Name = "^1Two", IPAddress = "127.0.0.1", Port = 2, PerformanceBucket = "zombies", Game = Reference.Game.T6 },
        new() { Name = "One", IPAddress = "127.0.0.1", Port = 1, PerformanceBucket = "S&D + more", Game = Reference.Game.IW4 },
        new() { Name = "Three", IPAddress = "127.0.0.1", Port = 3, PerformanceBucket = "Zombies", Game = Reference.Game.T5 },
        new() { Name = "None", IPAddress = "127.0.0.1", Port = 4, Game = Reference.Game.IW4 }
    ];

    private static List<SideContextMenuItem> Build(string? activeBucket = null, string? activeServer = null,
        string? bucketFilter = null) => StatsMenu.BuildItems(new TestNavigation(), "/stats/top", Servers, "Categories",
        activeBucket, activeServer, bucketFilter);

    [Fact]
    public void Buckets_are_listed_once_in_order_before_the_servers()
    {
        var items = Build();

        Assert.True(items[0].IsSectionHeader);
        Assert.Equal(["Categories", "S&D + More", "Zombies", "Two", "One", "Three", "None"],
            items.Select(item => item.Title));
        Assert.Equal(["IW4", "T6"], items.Skip(1).Take(2).Select(item => item.Meta));
        Assert.All(items.Skip(3), item => Assert.True(item.IsCollapse));
    }

    [Fact]
    public void Values_in_links_are_escaped()
    {
        var items = Build();

        Assert.Equal("/stats/top?category=S%26D%20%2B%20more", items[1].Reference);
        Assert.Equal("/stats/top?serverId=127.0.0.1%3A2", items[3].Reference);
    }

    [Fact]
    public void A_bucket_highlights_itself_and_filters_the_servers()
    {
        var items = Build(activeBucket: "ZOMBIES", bucketFilter: "ZOMBIES");

        Assert.Equal("Zombies", Assert.Single(items, item => item.IsActive).Title);
        Assert.Equal(["Two", "Three"], items.Where(item => item.IsCollapse).Select(item => item.Title));
    }

    [Fact]
    public void A_server_highlights_itself()
    {
        Assert.Equal("One", Assert.Single(Build(activeServer: "127.0.0.1:1"), item => item.IsActive).Title);
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/");
    }
}
