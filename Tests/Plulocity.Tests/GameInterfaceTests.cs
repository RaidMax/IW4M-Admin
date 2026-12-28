using System.Collections;
using System.Reflection;
using IW4MAdmin.Application.Plugin.CSharpScript;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;
using Xunit;
using static Data.Models.Client.EFClient;

namespace Plulocity.Tests;

/// <summary>The game interface as IW4MAdmin loads it, and that its commands and the games' scripts know each other.</summary>
[Collection("Shares the global translations and events")]
public class GameInterfaceTests
{
    private static readonly string Scripts = Path.Combine(Check.RepositoryRoot, "GameFiles", "GameInterface");
    private static readonly Lazy<Task<Assembly>> Compiled = new(() => new CsPluginCompiler(NullLogger<CsPluginCompiler>.Instance)
        .CompileFromFile(Path.Combine(Check.RepositoryRoot, "Plugins", "ScriptPlugins", "GameInterface.cs"), new CsPluginLoadContext()));

    private class Texts : ITranslationLookup
    {
        public string this[string key] => key;
    }

    private static async Task<List<Command>> CommandsAsync(CommandConfiguration? settings = null)
    {
        var plugin = await Compiled.Value;
        var state = Activator.CreateInstance(plugin.GetType("GameInterfaceState")!);
        return plugin.GetTypes().Where(type => type.IsSubclassOf(typeof(Command)) && !type.IsAbstract)
            .Select(type => (Command)Activator.CreateInstance(type, settings ?? new CommandConfiguration(), new Texts(), state)!).ToList();
    }

    private static string ScriptName(Command command) =>
        (string)command.GetType().GetProperty("ScriptCommand", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(command)!;

    [Fact]
    public async Task No_two_commands_share_a_name()
    {
        var words = (await CommandsAsync()).SelectMany(command => new[] { command.Name, command.Alias }).ToList();
        Assert.Equal(words.Distinct().Order(), words.Order());
    }

    [Fact]
    public async Task Every_command_has_a_category_in_the_help() =>
        Assert.All(await CommandsAsync(), command => Assert.False(string.IsNullOrEmpty(command.Category)));

    [Fact]
    public async Task Every_command_is_in_the_scripts()
    {
        var added = Directory.EnumerateFiles(Scripts, "*.gsc", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        Assert.All(await CommandsAsync(), command => Assert.Contains(added, script => script.Contains($"Command( \"{ScriptName(command)}\"")));
    }

    [Fact]
    public async Task What_changes_a_zombies_match_is_for_the_owner()
    {
        string[] names = ["points", "perk", "powerup", "revive", "respawn", "power", "opendoors", "round"];
        var commands = (await CommandsAsync()).Where(command => names.Contains(command.Name)).ToList();
        Assert.Equal(names.Length, commands.Count);
        Assert.All(commands, command => Assert.Equal(Permission.Owner, command.Permission));
    }

    [Fact]
    public async Task Games_saved_by_an_earlier_version_do_not_keep_the_new_ones_out()
    {
        CommandProperties Saved(params Server.Game[] games) => new() { Name = "x", Alias = "y", MinimumPermission = Permission.Moderator, SupportedGames = games };
        var settings = new CommandConfiguration();
        settings.Commands["NoClipCommand"] = Saved(Server.Game.IW4, Server.Game.IW5);
        settings.Commands["KillPlayerCommand"] = Saved(Server.Game.T6, Server.Game.IW4, Server.Game.IW5, Server.Game.T4, Server.Game.T5);
        settings.Commands["HideCommand"] = Saved(Server.Game.T6); // which the owner chose
        var commands = (await CommandsAsync(settings)).ToDictionary(command => command.GetType().Name);
        Assert.Contains(Server.Game.T7, commands["NoClipCommand"].SupportedGames);
        Assert.Contains(Server.Game.IW2, commands["KillPlayerCommand"].SupportedGames);
        Assert.Equal([Server.Game.T6], commands["HideCommand"].SupportedGames);
        Assert.Equal(("x", Permission.Moderator), (commands["NoClipCommand"].Name, commands["NoClipCommand"].Permission));
    }

    [Fact]
    public async Task Headers_can_have_the_signs_that_separate_them()
    {
        var parse = (await Compiled.Value).GetType("GameInterfacePlugin")!.GetMethod("ParseHeaders", BindingFlags.Static | BindingFlags.NonPublic)!;
        var headers = ((IEnumerable)parse.Invoke(null, ["Authorization:Basic a:b, c,Referer:https://example.com/x,X-Empty:,"])!).Cast<(string, string)>();
        Assert.Equal([("Authorization", "Basic a:b, c"), ("Referer", "https://example.com/x"), ("X-Empty", "")], headers);
    }

    [Fact]
    public async Task Each_server_has_its_own_way_to_exchange_data()
    {
        var plugin = await Compiled.Value;
        Assert.Null(plugin.GetType("GameInterfaceState")!.GetProperty("BusMode"));
        Assert.NotNull(plugin.GetType("ServerState")!.GetProperty("BusMode"));
    }

    [Fact]
    public void What_tools_install_is_all_there()
    {
        var gameFiles = Path.GetDirectoryName(Scripts)!;
        using var list = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(gameFiles, "install.json")));
        var sources = list.RootElement.GetProperty("games").EnumerateObject()
            .SelectMany(game => new[] { "files", "plulocity" }.Where(kind => game.Value.TryGetProperty(kind, out _)).SelectMany(kind => game.Value.GetProperty(kind).EnumerateObject()))
            .Select(file => file.Value.GetString()!).ToHashSet();
        Assert.All(sources, source => Assert.True(File.Exists(Path.Combine(gameFiles, source)), source));

        // not for Plutainer's games, optional, or made into something else
        string[] others = ["_integration_iw6.gsc", "example_module.gsc", "_integration_t6_file_bus.gsc", "_integration_iw1_game.gsc", "_integration_iw2_game.gsc"];
        var missing = new[] { "GameInterface", "ZombieStats" }.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(gameFiles, folder), "*.gs?", SearchOption.AllDirectories))
            .Select(file => Path.GetRelativePath(gameFiles, file).Replace('\\', '/'))
            .Where(file => !sources.Contains(file) && !others.Contains(Path.GetFileName(file)))
            .Where(file => !File.Exists(Path.Combine(gameFiles, file.Replace(".gsc", ".compiled.gsc"))) && !file.EndsWith("_integration_t7_game.gsc"));
        Assert.Empty(missing);
    }

    [Theory]
    [InlineData("IW1/_integration_iw1.gsc"), InlineData("IW2/_integration_iw2.gsc"), InlineData("T7/_integration_t7.gsc")]
    public void The_made_scripts_are_up_to_date(string made)
    {
        // a cheap sign of it: every message of the shared commands is in them
        var texts = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(Scripts, "Shared", "_integration_commands.gsc")), "Reply\\( event, \"([^\"]+)\"").Select(match => match.Groups[1].Value);
        var script = File.ReadAllText(Path.Combine(Scripts, made));
        Assert.All(texts, text => Assert.Contains(text, script));
    }
}
