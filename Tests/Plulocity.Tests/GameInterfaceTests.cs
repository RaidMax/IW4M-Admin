using System.Collections;
using System.Reflection;
using EFAlias = Data.Models.EFAlias;
using EFClient = SharedLibraryCore.Database.Models.EFClient;
using IW4MAdmin.Application.Plugin.CSharpScript;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Exceptions;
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
        // the owner chose those of the last three
        var settings = Saved(("NoClipCommand", [Server.Game.IW4, Server.Game.IW5]), ("KillPlayerCommand", Former), ("HideCommand", [Server.Game.T6]), ("AlertCommand", [Server.Game.IW4, Server.Game.IW5]), ("KickCommand", Former));
        Migrate(settings);
        var commands = (await CommandsAsync(settings)).ToDictionary(command => command.GetType().Name);
        Assert.Contains(Server.Game.T7, commands["NoClipCommand"].SupportedGames);
        Assert.Contains(Server.Game.IW2, commands["KillPlayerCommand"].SupportedGames);
        Assert.Equal([Server.Game.T6], commands["HideCommand"].SupportedGames);
        Assert.Equal([Server.Game.IW4, Server.Game.IW5], commands["AlertCommand"].SupportedGames);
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
        var commands = (await CommandsAsync()).Where(command => command.RequiresTarget).ToList();
        string[] needName = ["kill", "slap", "alert", "lockcontrols", "gotoplayer", "playertome", "spectate"];
        Assert.Equal(needName.Order(), commands.Where(command => !command.TargetsSelfByDefault).Select(command => command.Name).Order());
        Assert.All(commands, command => Assert.Equal(("player", needName.Contains(command.Name)), (command.Arguments[0].Name, command.Arguments[0].Required)));
        Assert.Equal((0, 1), (commands.Single(command => command.Name == "noclip").RequiredArgumentCount, commands.Single(command => command.Name == "points").RequiredArgumentCount));
    }

    /// <summary>What the scripts get if somebody types it: the command, the slots of who used it and on whom, and the data</summary>
    private static async Task<(string? Sent, List<string> Told)> TypeAsync(string text, bool? isUpToDate = true, bool isOnServer = true)
    {
        var plugin = await Compiled.Value;
        var manager = (GroupTests.FakeManager)(object)DispatchProxy.Create<IManager, GroupTests.FakeManager>();
        var server = TestNetwork.Server("alpha", 1, manager);
        EFClient Client(int slot, string name) => new() { ClientId = slot, NetworkId = 100 + slot, ClientNumber = slot, CurrentAlias = new EFAlias { Name = name }, Level = Permission.Owner, CurrentServer = server };
        var (ann, bob) = (Client(3, "Ann"), Client(7, "Bob"));
        while (server.Clients.Count < 18) server.Clients.Add(null);
        if (isOnServer) server.Clients[3] = ann;
        server.Clients[7] = bob; server.Clients[8] = Client(8, "Bobby");

        var state = Activator.CreateInstance(plugin.GetType("GameInterfaceState")!)!; dynamic serverState = Activator.CreateInstance(plugin.GetType("ServerState")!, server)!;
        serverState.Enabled = true; serverState.IsUpToDate = isUpToDate;
        state.GetType().GetMethod("SetServerState")!.Invoke(state, [server.Id, serverState]);
        var commands = plugin.GetTypes().Where(type => type.IsSubclassOf(typeof(Command)) && !type.IsAbstract).Select(type => (Command)Activator.CreateInstance(type, new CommandConfiguration(), new Texts(), state)!).ToList();

        var typed = new GameEvent { Type = GameEvent.EventType.Command, Owner = server, Data = text, Origin = ann, IsRemote = true, CorrelationId = Guid.NewGuid() };
        manager.Told = typed.Output;
        manager.Usable = [.. commands];
        try
        {
            var command = await CommandProcessing.ValidateCommand(typed, new ApplicationConfiguration(), new CommandConfiguration());
            await command.ExecuteAsync(typed);
        }
        catch (CommandException)
        {
        }

        var sent = ((IEnumerable<string>)serverState.Bus.Pending).SingleOrDefault()?.Split('\x1d');
        return (sent is null ? null : $"{sent[2]} {sent[3]} {sent[4]} {sent[5].Replace('\x1f', '=')}".Trim(), typed.Output);
    }

    [Theory]
    [InlineData("!noclip", "NoClip 3 3"), InlineData("!noclip 7", "NoClip 3 7"), InlineData("!hide \"Bobby\"", "Hide 3 8"), InlineData("!god bobb", "God 3 8")]
    [InlineData("!points 500", "GivePoints 3 3 points=500"), InlineData("!points bobby 500", "GivePoints 3 8 points=500"), InlineData("!points 7 500", "GivePoints 3 7 points=500")]
    [InlineData("!giveweapon ak47_mp", "GiveWeapon 3 3 weaponName=ak47_mp"), InlineData("!giveweapon 7 ak47_mp", "GiveWeapon 3 7 weaponName=ak47_mp")]
    [InlineData("!freeze", "FreezeAll 3 -1"), InlineData("!freeze 7", "LockControls 3 7"), InlineData("!freeze Ann", "LockControls 3 3"), InlineData("!freeze 3", "LockControls 3 3"), InlineData("!kill 7", "Kill 3 7"), InlineData("!goto 1 2 3", "Goto 3 -1 x=1\x1ey=2\x1ez=3")]
    [InlineData("!noclip nobody", null), InlineData("!noclip bob", null), InlineData("!kill", null), InlineData("!points", null), InlineData("!points bobby", null)]
    public async Task A_player_can_be_named(string text, string? sent)
    {
        var result = await TypeAsync(text);
        Assert.Equal(sent, result.Sent);
        Assert.Equal(sent is null, result.Told.Count > 0);
    }

    [Fact]
    public async Task Who_is_not_on_the_server_does_not_hit_somebody_else()
    {
        Assert.Equal("NoClip -1 7", (await TypeAsync("!noclip 7", isOnServer: false)).Sent);
        Assert.Equal("FreezeAll -1 -1", (await TypeAsync("!freeze", isOnServer: false)).Sent);
        var alone = await TypeAsync("!noclip", isOnServer: false);
        Assert.Equal((null, "COMMAND_TARGET_NOTFOUND"), (alone.Sent, Assert.Single(alone.Told)));
    }

    [Theory]
    [InlineData(false, "are too old and need to be updated")]
    [InlineData(null, "have not answered yet")]
    public async Task Nothing_is_sent_to_scripts_that_are_too_old_or_not_there_yet_but_the_player_hears_of_it(bool? isUpToDate, string told)
    {
        foreach (var text in new[] { "!noclip", "!kill 7", "!heal" })
        {
            var result = await TypeAsync(text, isUpToDate);
            Assert.Null(result.Sent);
            Assert.Contains(told, Assert.Single(result.Told));
        }
    }

    /// <summary>Over dvars as over the agent link: only an answer without a version makes them old, not that there is none yet</summary>
    [Fact]
    public async Task Old_scripts_are_warned_of_once_and_left_alone_until_they_are_updated()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var plugin = await Compiled.Value; var type = plugin.GetType("GameInterfacePlugin")!;
        var connection = DispatchProxy.Create<IScriptMessageConnection, FakeMessages>(); var messages = (FakeMessages)connection;
        var server = TestNetwork.Server("alpha", 1, (GroupTests.FakeManager)(object)DispatchProxy.Create<IManager, GroupTests.FakeManager>());
        typeof(Server).GetProperty(nameof(Server.Connection))!.SetValue(server, connection);
        dynamic serverState = Activator.CreateInstance(plugin.GetType("ServerState")!, server)!;
        serverState.Enabled = true;
        var state = Activator.CreateInstance(plugin.GetType("GameInterfaceState")!)!;
        state.GetType().GetMethod("SetServerState")!.Invoke(state, [server.Id, serverState]);
        var game = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        dynamic warnings = Activator.CreateInstance(typeof(Warnings<>).MakeGenericType(type))!;
        type.GetField("_logger", hidden)!.SetValue(game, warnings);
        type.GetField("_state", hidden)!.SetValue(game, state);
        List<string> heard = warnings.Heard;

        async Task Says(string message)
        {
            messages.Heard!("iw4madmin", message);
            await (Task)type.GetMethod("ExchangeAsync", hidden)!.Invoke(game, [server, serverState, CancellationToken.None])!;
        }

        const string answer = "0\u001dGetBusModeRequested\u001d\u001d-1\u001dmode\u001frcon";
        const string asks = "1\u001dClientDataRequested\u001dNone\u001d5\u001d"; // nobody is in that slot, which is answered and logged

        await Says(asks); // a player can be there before the scripts have answered
        Assert.Contains("could not find client slot", Assert.Single(heard));
        Assert.Single(messages.Sent);
        Assert.Null((bool?)serverState.IsUpToDate);
        heard.Clear();

        await Says(answer + "\u001eversion\u001f3");
        await Says(answer + "\u001eversion\u001f3"); // as after each change of the map
        Assert.True((bool?)serverState.IsUpToDate);
        Assert.Empty(heard);

        await Says(answer);
        await Says(answer);
        await Says(asks);
        Assert.False((bool?)serverState.IsUpToDate);
        Assert.Contains("too old", Assert.Single(heard));
        Assert.Single(messages.Sent);

        serverState.AskedAt = DateTime.UtcNow.AddMinutes(-1); // they are asked again now and then, in case they were updated
        await Says(asks);
        await Says(asks);
        Assert.Equal(2, messages.Sent.Count);
        Assert.Contains("GetBusModeRequested", messages.Sent[1]);

        await Says(answer + "\u001eversion\u001f3");
        Assert.True((bool?)serverState.IsUpToDate);
        Assert.Single(heard);
    }

    [Fact]
    public void All_scripts_tell_their_version()
    {
        string[] answering = ["Shared/_integration_shared.gsc", "IW1/_integration_iw1.gsc", "IW2/_integration_iw2.gsc", "T7/_integration_t7.gsc"];
        Assert.All(answering, script => Assert.Contains("data[\"version\"] = ", File.ReadAllText(Path.Combine(Scripts, script))));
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

    public class FakeDvars : DispatchProxy
    {
        public readonly List<string> Set = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "SetDvarAsync") return null;
            Set.Add($"{args![0]} {args[1]}");
            return method.ReturnType == typeof(Task) ? Task.CompletedTask : Task.FromResult(true);
        }
    }

    /// <summary>What each game made of a quote was tried on a real server</summary>
    [Theory]
    [InlineData("PlutoniumT4", 2), InlineData("PlutoniumT4COZM", 2), InlineData("PlutoniumT5", 2), InlineData("PlutoniumT6", 2), InlineData("PIW5", 2), InlineData("CoD2", 2), InlineData("IW4x", 1)]
    public async Task A_quote_is_written_as_the_console_of_the_game_takes_it(string parser, int slashes)
    {
        var script = await new CsPluginCompiler(NullLogger<CsPluginCompiler>.Instance).CompileFromFile(Path.Combine(Check.RepositoryRoot, "Plugins", "ScriptPlugins", $"Parser{parser}.cs"), new CsPluginLoadContext());
        var server = TestNetwork.Server("alpha", 1, (GroupTests.FakeManager)(object)DispatchProxy.Create<IManager, GroupTests.FakeManager>());
        var events = new IW4MAdmin.Application.EventParsers.BaseEventParser(GroupTests.Regexes(), NullLogger.Instance, new ApplicationConfiguration(), null!);
        ((IParserDefinition)Activator.CreateInstance(script.GetTypes().Single(type => type.IsAssignableTo(typeof(IParserDefinition))))!).Configure(server.RconParser, events);
        var connection = DispatchProxy.Create<IGameServerConnection, FakeDvars>();
        typeof(Server).GetProperty(nameof(Server.Connection))!.SetValue(server, connection);

        dynamic bus = Activator.CreateInstance((await Compiled.Value).GetType("DvarBus")!, server)!;
        bus.Pending.Enqueue("a \"b\"");
        await bus.SendPendingAsync(default(CancellationToken));
        var quote = new string('\\', slashes) + '"';
        Assert.Equal($"sv_iw4madmin_out a {quote}b{quote}", Assert.Single(((FakeDvars)(object)connection).Set));
    }

    public class Warnings<T> : ILogger<T>
    {
        public readonly List<string> Heard = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> text)
        {
            if (level >= LogLevel.Warning) Heard.Add(text(state, exception));
        }
    }

    [Fact]
    public async Task One_message_that_fails_does_not_lose_those_that_came_with_it()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var plugin = await Compiled.Value; var type = plugin.GetType("GameInterfacePlugin")!;
        var connection = DispatchProxy.Create<IScriptMessageConnection, FakeMessages>(); var messages = (FakeMessages)connection;
        var server = TestNetwork.Server("alpha", 1, (GroupTests.FakeManager)(object)DispatchProxy.Create<IManager, GroupTests.FakeManager>());
        typeof(Server).GetProperty(nameof(Server.Connection))!.SetValue(server, connection);
        var state = Activator.CreateInstance(plugin.GetType("ServerState")!, server)!;
        // nothing it needs to add a command is there, so that fails
        var game = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        dynamic warnings = Activator.CreateInstance(typeof(Warnings<>).MakeGenericType(type))!;
        type.GetField("_logger", hidden)!.SetValue(game, warnings);

        foreach (var name in new[] { "first", "second" }) messages.Heard!("iw4madmin", $"0\u001dRegisterCommandRequested\u001d\u001d\u001dname\u001f{name}\u001ealias\u001f{name[0]}");
        await (Task)type.GetMethod("ExchangeAsync", hidden)!.Invoke(game, [server, state, CancellationToken.None])!;
        Assert.Equal(2, ((List<string>)warnings.Heard).Count);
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
