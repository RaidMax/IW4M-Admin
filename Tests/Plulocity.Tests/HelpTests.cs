using System.Text.RegularExpressions;
using IW4MAdmin.Application.Commands;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;
using Xunit;
using Xunit.Abstractions;

namespace Plulocity.Tests;

/// <summary>What !help answers in a game's chat.</summary>
[Collection("Shares the global translations and events")]
public class HelpTests(ITestOutputHelper output)
{
    private class Texts : ITranslationLookup
    {
        private const string Category = "COMMANDS_HELP_CATEGORY_";

        public string this[string key] => key switch
        {
            "COMMANDS_HELP_CATEGORIES" => "Commands by category:",
            "COMMANDS_HELP_CATEGORIES_HINT" => "Type (Color::Yellow){{prefix}}{{help}} <category>(Color::White) for its commands, or (Color::Yellow){{prefix}}{{help}} <command>(Color::White) for how to use one",
            "COMMANDS_HELP_NEXT_PAGE" => "more with (Color::Yellow){{command}}(Color::White)",
            "COMMANDS_HELP_SIMILAR" => "Did you mean:",
            _ when key.StartsWith(Category) => key[Category.Length..].ToLowerInvariant(),
            _ => key
        };
    }

    private class Some : Command
    {
        public Some(string name, string alias, string? category, string description = "") : base(new CommandConfiguration(), new Texts()) =>
            (Name, Alias, Category, Description) = (name, alias, category, description);

        public override Task ExecuteAsync(GameEvent gameEvent) => Task.CompletedTask;
    }

    private static readonly List<IManagerCommand> Commands =
    [
        new Some("noclip", "nc", CommandCategories.Fun, "fly through walls"), new Some("gotoplayer", "g2p", CommandCategories.Fun, "teleport to a player"),
        new Some("kick", "k", CommandCategories.Punish, "kick a player"), new Some("players", "pl", CommandCategories.Info), new Some("mine", "mi", null), new Some("fun", "fn", null, "tells a joke"),
        .. Enumerable.Range(0, 60).Select(i => new Some($"command{i:00}", $"c{i}", CommandCategories.Manage))
    ];

    private IReadOnlyList<string> Help(string request)
    {
        var lines = new HelpCommand(new CommandConfiguration(), new Texts()).GetHelp(request, Commands);
        lines.ToList().ForEach(output.WriteLine);
        Assert.All(lines, line => Assert.InRange(Regex.Replace(line, @"\(Color::\w+\)", "").Length, 1, 120));
        Assert.InRange(lines.Count, 1, 4);
        return lines;
    }

    [Fact]
    public void Alone_it_only_names_the_categories()
    {
        var lines = Help("");
        Assert.EndsWith("info, punish, fun, manage, other", lines[0]);
        Assert.Equal("Type (Color::Yellow)!help <category>(Color::White) for its commands, or (Color::Yellow)!help <command>(Color::White) for how to use one", lines[1]);
    }

    [Fact]
    public void A_category_shows_its_commands_a_page_at_a_time()
    {
        Assert.Equal(["(Color::Yellow)fun(Color::White)", "gotoplayer, noclip"], Help("Fun"));
        var pages = new[] { Help("manage"), Help("manage 2"), Help("manage 3") };
        Assert.Contains("!help manage 2", pages[0][0]);
        Assert.DoesNotContain("more", pages[2][0]);
        Assert.Equal(60, pages.SelectMany(page => page.Skip(1)).SelectMany(line => line.Split(", ")).Distinct().Count());
        Assert.Equal(pages[2], Help("manage 99"));
    }

    [Theory]
    [InlineData("noclip")]
    [InlineData("NC")]
    [InlineData("!noclip")]
    public void A_command_is_explained(string request) =>
        Assert.StartsWith("(Color::Yellow)!noclip(Color::White) (!nc): fly through walls", Help(request)[0]);

    [Fact]
    public void A_category_comes_before_a_command_of_the_same_name_unless_it_has_the_prefix()
    {
        Assert.Equal("(Color::Yellow)fun(Color::White)", Help("fun")[0]);
        Assert.StartsWith("(Color::Yellow)!fun(Color::White) (!fn): tells a joke", Help("!fun")[0]);
        Assert.StartsWith("(Color::Yellow)!players", Help("players")[0]); // no command here is in that category
    }

    [Fact]
    public void A_category_of_a_plugin_is_shown_by_its_own_name()
    {
        var lines = new HelpCommand(new CommandConfiguration(), new Keys()).GetHelp("", [new Some("bet", "b", "Casino"), new Some("kick", "k", CommandCategories.Punish)]);
        Assert.Equal("COMMANDS_HELP_CATEGORIES COMMANDS_HELP_CATEGORY_PUNISH, casino", lines[0]);
    }

    private class Keys : ITranslationLookup
    {
        public string this[string key] => key;
    }

    [Fact]
    public void Something_similar_is_offered()
    {
        Assert.EndsWith("gotoplayer", Help("tele")[0]);
        Assert.EndsWith("noclip", Help("clip")[0]);
        Assert.Equal(["COMMANDS_HELP_NOTFOUND"], Help("xyz"));
    }
}
