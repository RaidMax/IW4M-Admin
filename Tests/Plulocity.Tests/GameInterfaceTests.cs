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

    private static readonly Server.Game[] Former = [Server.Game.T6, Server.Game.IW4, Server.Game.IW5, Server.Game.T4, Server.Game.T5];

    private static CommandConfiguration Saved(params (string Command, Server.Game[] Games)[] commands)
    {
        var settings = new CommandConfiguration();
        foreach (var (command, games) in commands) settings.Commands[command] = new() { Name = "x", Alias = "y", MinimumPermission = Permission.Moderator, SupportedGames = games };
        return settings;
    }

    private static void Migrate(CommandConfiguration? settings) => typeof(CsPluginCompiler).Assembly.GetType("IW4MAdmin.Application.Migration.ConfigurationMigration")!
        .GetMethod("ClearGameInterfaceGames20261229")!.Invoke(null, [settings]);

    [Fact]
    public async Task Games_saved_by_an_earlier_version_do_not_keep_the_new_ones_out()
    {
        // the owner chose those of the last two
        var settings = Saved(("NoClipCommand", [Server.Game.IW4, Server.Game.IW5]), ("KillPlayerCommand", Former), ("HideCommand", [Server.Game.T6]), ("KickCommand", Former));
        Migrate(settings);
        var commands = (await CommandsAsync(settings)).ToDictionary(command => command.GetType().Name);
        Assert.Contains(Server.Game.T7, commands["NoClipCommand"].SupportedGames);
        Assert.Contains(Server.Game.IW2, commands["KillPlayerCommand"].SupportedGames);
        Assert.Equal([Server.Game.T6], commands["HideCommand"].SupportedGames);
        Assert.Equal(Former, settings.Commands["KickCommand"].SupportedGames);
        Assert.Equal(("x", Permission.Moderator), (commands["NoClipCommand"].Name, commands["NoClipCommand"].Permission));
    }

    [Fact]
    public void The_saved_games_are_only_cleared_once()
    {
        var settings = Saved(("NoClipCommand", Former), ("HealCommand", []));
        Migrate(settings);
        Assert.Equal(Former, settings.Commands["NoClipCommand"].SupportedGames);
        Migrate(null);
    }

    [Fact]
    public async Task Without_a_name_a_command_is_for_whoever_uses_it_or_needs_one()
    {
        var commands = (await CommandsAsync()).ToDictionary(command => command.Name);
        Assert.All(["heal", "god", "ammo", "where", "return"], name => Assert.Equal((true, true, 0), (commands[name].RequiresTarget, commands[name].TargetsSelfByDefault, commands[name].RequiredArgumentCount)));
        Assert.Equal((true, false, 1), (commands["kill"].RequiresTarget, commands["kill"].TargetsSelfByDefault, commands["kill"].RequiredArgumentCount));
    }

    [Fact]
    public async Task Texts_are_english_until_there_is_a_translation()
    {
        var kill = (await CommandsAsync()).Single(command => command.Name == "kill");
        Assert.Equal(("kill a player", "player"), (kill.Description, kill.Arguments[0].Name));
    }

    [Fact]
    public async Task Headers_are_split_at_commas_and_the_first_colon()
    {
        var parse = (await Compiled.Value).GetType("GameInterfacePlugin")!.GetMethod("ParseHeaders", BindingFlags.Static | BindingFlags.NonPublic)!;
        var headers = ((IEnumerable)parse.Invoke(null, ["Authorization:Bearer abc=,Referer:https://example.com/x,X-Empty:,"])!).Cast<(string, string)>();
        Assert.Equal([("Authorization", "Bearer abc="), ("Referer", "https://example.com/x"), ("X-Empty", "")], headers);
    }

    [Fact]
    public async Task A_file_holds_one_message_and_what_the_game_says_goes_first()
    {
        var folder = Directory.CreateTempSubdirectory(); var (inFile, outFile) = (Path.Combine(folder.FullName, "in"), Path.Combine(folder.FullName, "out"));
        var settings = new Dictionary<string, string> { ["mode"] = "file", ["directory"] = $"'{folder.FullName}'", ["inLocation"] = "in", ["outLocation"] = "out" };
        dynamic bus = (await Compiled.Value).GetType("FileBus")!.GetMethod("TryCreate")!.Invoke(null, [settings])!;
        await File.WriteAllTextAsync(inFile, "from the game");
        bus.Pending.Enqueue("a \"quote\""); bus.Pending.Enqueue("second");
        Assert.Equal(["from the game"], (IEnumerable<string>)await bus.ReceiveAsync(default(CancellationToken)));
        await bus.SendPendingAsync(default(CancellationToken));
        Assert.Equal(("", false), (await File.ReadAllTextAsync(inFile), File.Exists(outFile)));
        Assert.Empty((IEnumerable<string>)await bus.ReceiveAsync(default(CancellationToken)));
        await bus.SendPendingAsync(default(CancellationToken));
        Assert.Equal("a \"quote\"", await File.ReadAllTextAsync(outFile));
        folder.Delete(true);
    }

    public class FakeMessages : DispatchProxy
    {
        public Action<string, string>? Heard;
        public readonly List<string> Sent = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "add_ScriptMessageReceived": Heard += (Action<string, string>)args![0]!; return null;
                case "remove_ScriptMessageReceived": Heard -= (Action<string, string>)args![0]!; return null;
                case "SendScriptMessageAsync": Sent.Add($"{args![0]} {args[1]}"); return Task.CompletedTask;
                default: return null;
            }
        }
    }

    [Fact]
    public async Task Each_server_uses_the_bus_that_its_scripts_do()
    {
        var plugin = await Compiled.Value;
        var connection = DispatchProxy.Create<IScriptMessageConnection, FakeMessages>(); var messages = (FakeMessages)connection;
        dynamic State(IGameServerConnection? by) { var server = TestNetwork.Server("alpha", 1, (GroupTests.FakeManager)(object)DispatchProxy.Create<IManager, GroupTests.FakeManager>()); typeof(Server).GetProperty(nameof(Server.Connection))!.SetValue(server, by); return Activator.CreateInstance(plugin.GetType("ServerState")!, server)!; }
        string Bus(dynamic state) => ((object)state.Bus).GetType().Name;

        var plain = State(null); Assert.Equal("DvarBus", Bus(plain));
        plain.Send("first", false); plain.Send("first", true); plain.Send("second", false);
        plain.ChooseBus(new Dictionary<string, string> { ["mode"] = "file", ["directory"] = "d", ["inLocation"] = "i", ["outLocation"] = "o" });
        Assert.Equal("FileBus", Bus(plain)); Assert.Equal(["first", "second"], (IEnumerable<string>)plain.Bus.Pending);
        plain.ChooseBus(null); Assert.Equal("DvarBus", Bus(plain));

        var linked = State(connection); Assert.Equal("DvarBus", Bus(linked));
        linked.Send("waits", false); messages.Heard!("other", "x"); Assert.Equal("DvarBus", Bus(linked));
        messages.Heard!("iw4madmin", "hello"); Assert.Equal("MessageBus", Bus(linked));
        linked.ChooseBus(new Dictionary<string, string> { ["mode"] = "rcon" }); Assert.Equal("MessageBus", Bus(linked));
        Assert.Equal(["hello"], (IEnumerable<string>)await linked.Bus.ReceiveAsync(default(CancellationToken)));
        await linked.Bus.SendPendingAsync(default(CancellationToken)); Assert.Equal(["iw4madmin waits"], messages.Sent);
        linked.Dispose(); Assert.Null(messages.Heard);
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
