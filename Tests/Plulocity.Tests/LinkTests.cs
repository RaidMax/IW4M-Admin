using System.Text;
using IW4MAdmin.Application.EventParsers;
using IW4MAdmin.Application.RConParsers;
using IW4MAdmin.Plugins.Plulocity.Link;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.RCon;
using Xunit;

namespace Plulocity.Tests;

/// <summary>One server that is watched and controlled through its network's proxy.</summary>
[Collection("Shares the global translations and events")]
public class LinkTests : IDisposable
{
    private readonly FakeNetwork _proxy = new(("alpha", 1001));
    private readonly TestNetwork _test;

    public LinkTests()
    {
        Utilities.DefaultLogger ??= NullLogger.Instance;
        _test = new TestNetwork(_proxy);
    }

    public void Dispose() => _test.Dispose();

    private Server Alpha => _test.Servers[0];
    private LinkConnection Connection => (LinkConnection)Alpha.Connection;
    private static PlayerJoined Ann(ulong visit = 5) => new() { Connection = visit, Id = "70", Name = "Ann", Slot = 2, Address = "1.2.3.4:28960" };

    /// <summary>What IW4MAdmin's server gets to deal with, which is done with each at once</summary>
    private async Task<List<GameEvent>> EventsAsync()
    {
        var parser = new BaseEventParser(GroupTests.Regexes(), NullLogger.Instance, new ApplicationConfiguration(), null!);
        parser.Configuration.GuidNumberStyle = System.Globalization.NumberStyles.Integer;
        var linked = _test.Link.Find("alpha")!;
        await FakeNetwork.Until(() => linked.Received == (_proxy["alpha"].Start, _proxy["alpha"].Sequence));
        var all = new List<GameEvent>();
        using var stop = new CancellationTokenSource(300);

        try
        {
            await foreach (var item in Connection.CreateLogReader(parser).ReadEventsAsync(Alpha, stop.Token))
            {
                all.Add(item);
                if (item.Type == GameEvent.EventType.PreConnect)
                {
                    Alpha.Clients.RemoveAll(client => client.NetworkId == item.Origin.NetworkId); // moved to the new slot
                    Alpha.Clients.Add(item.Origin);
                }

                if (item.Type == GameEvent.EventType.PreDisconnect) Alpha.Clients.RemoveAll(client => client.NetworkId == item.Origin.NetworkId);
                item.Complete();
            }
        }
        catch (OperationCanceledException)
        {
        }

        return all;
    }

    // ---- what happens ----

    [Fact]
    public async Task What_comes_twice_counts_once()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann());
        _proxy.Log("alpha", "  0:02 say;70;2;Ann;once");
        var linked = _test.Link.Find("alpha")!;
        await FakeNetwork.Until(() => linked.Received == (_proxy["alpha"].Start, _proxy["alpha"].Sequence));
        _proxy["alpha"].Sequence--;
        _proxy.Log("alpha", "  0:02 say;70;2;Ann;once");
        _proxy.Log("alpha", "  0:03 say;70;2;Ann;twice");

        Assert.Equal(["once", "twice"], (await EventsAsync()).Where(item => item.Type == GameEvent.EventType.Say).Select(item => item.Data));
    }

    [Fact]
    public async Task A_server_that_was_taken_out_meanwhile_is_let_go_of_and_can_come_back()
    {
        using var proxy = new FakeNetwork(("alpha", 1), ("bravo", 2));
        Assert.True(LinkAddress.TryParse(proxy.Line, out var address));
        using var link = new NetworkLink(address, new SavedPositions(null, NullLogger.Instance), NullLogger.Instance) { NamingTime = TimeSpan.FromMilliseconds(200) };
        link.Start();
        await FakeNetwork.Until(() => link.Servers.Count == 2);
        var bravo = link.Find("bravo")!;
        var port = proxy["bravo"];
        proxy.Servers.Remove(port); // and nobody says so
        proxy.Cut();
        await FakeNetwork.Until(() => bravo.IsRemoved);
        Assert.Equal("alpha", Assert.Single(link.Servers).Name);

        proxy.Servers.Add(port);
        proxy.Tell("bravo");
        await FakeNetwork.Until(() => link.Servers.Count == 2);
        Assert.Same(bravo, link.Find("bravo")); // or whoever monitors it would hear nothing more
    }

    [Fact]
    public async Task Someone_back_in_another_slot_stays_when_the_old_one_is_let_go_of()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann(5));
        await EventsAsync();
        var again = Ann(6);
        again.Slot = 4;
        _proxy.Happen("alpha", "player.joined", again);
        _proxy.Happen("alpha", "player.left", new PlayerLeft { Connection = 5 });
        await FakeNetwork.Until(() => _test.Link.Find("alpha")!.Received.Sequence == 3);
        Assert.DoesNotContain(await EventsAsync(), item => item.Type == GameEvent.EventType.PreDisconnect);
    }

    [Fact]
    public async Task What_makes_no_sense_does_not_stop_the_rest()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", new PlayerJoined { Connection = 4, Id = "00", Name = "Nobody", Slot = 1 });
        _proxy.Happen("alpha", "player.joined", new LogLine { Line = [0xFF, 0xFF, 0xFF] });
        _proxy.Happen("alpha", "player.joined", Ann(5));
        Assert.Equal("Ann", Assert.Single(await EventsAsync()).Origin.Name);
        _proxy.Tell("alpha");
        Assert.Equal("Ann", Assert.Single((await Connection.GetStatusAsync(CancellationToken.None))!.Clients).Name);
    }

    [Fact]
    public async Task Scripts_can_be_written_to_and_write_themselves()
    {
        await _test.StartAsync();
        var scripts = Assert.IsAssignableFrom<IScriptMessageConnection>(Alpha.Connection);
        List<string> heard = [];
        scripts.ScriptMessageReceived += (channel, text) => heard.Add($"{channel} {text}");
        _proxy.Happen("alpha", "script", new ScriptMessage { Channel = "iw4madmin", Text = Encoding.Latin1.GetBytes("1\u001done caf\u00e9") });
        _proxy.Happen("alpha", "script", new ScriptMessage { Connection = 5, Channel = "iw4madmin", Text = "about a player"u8.ToArray() });
        _proxy.Happen("alpha", "script", new ScriptMessage { Channel = "other", Text = "two"u8.ToArray() });

        Assert.Empty(await EventsAsync());
        Assert.Equal(["iw4madmin 1\u001done caf\u00e9", "other two"], heard);

        await scripts.SendScriptMessageAsync("iw4madmin", "caf\u00e9\u001e", CancellationToken.None);
        var sent = _proxy.Received.Single(item => item.Type == "script.send");
        Assert.Equal(("alpha", "iw4madmin"), (sent.Server, sent.Message.Read<ScriptMessage>().Channel));
        Assert.Equal(Encoding.Latin1.GetBytes("caf\u00e9\u001e"), sent.Message.Read<ScriptMessage>().Text);
    }

    [Fact]
    public async Task Joins_and_leaves_are_told_once_and_not_by_the_log()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann());
        _proxy.Log("alpha", "  0:01 J;70;2;Ann");
        _proxy.Log("alpha", "  0:02 say;70;2;Ann;hello");
        _proxy.Log("alpha", "  0:03 Q;70;2;Ann");
        _proxy.Happen("alpha", "player.left", new PlayerLeft { Connection = 5 });

        var events = await EventsAsync();
        Assert.Equal([GameEvent.EventType.PreConnect, GameEvent.EventType.Say, GameEvent.EventType.PreDisconnect], events.Select(item => item.Type));
        Assert.Equal((70L, "Ann", 2, "1.2.3.4"), (events[0].Origin.NetworkId, events[0].Origin.Name, events[0].Origin.ClientNumber, events[0].Origin.IPAddressString));
        Assert.Equal("hello", events[1].Data);
    }

    [Fact]
    public async Task Who_came_and_went_unnoticed_is_made_up_for_by_the_next_state()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann());
        await EventsAsync();
        // the game started again, with someone else on
        (_proxy["alpha"].Start, _proxy["alpha"].Sequence) = (_proxy["alpha"].Start + 100, 3);
        _proxy.Tell("alpha", state => state.Players = [new Person { Connection = 9, Id = "71", Name = "Bob" }]);
        Assert.Equal([(GameEvent.EventType.PreDisconnect, 70L), (GameEvent.EventType.PreConnect, 71L)], (await EventsAsync()).Skip(1).Select(item => (item.Type, item.Origin.NetworkId))); // but for Ann, who is told to each reader
    }

    /// <summary>A state can be sent just before someone joins, and arrive just after.</summary>
    [Fact]
    public async Task A_state_from_before_a_join_takes_nobody_away()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann());
        _proxy["alpha"].Sequence--;
        _proxy.Tell("alpha");
        _proxy["alpha"].Sequence++;
        Assert.Equal(GameEvent.EventType.PreConnect, Assert.Single(await EventsAsync()).Type);
        Assert.Equal(70, Assert.Single((await Connection.GetStatusAsync(CancellationToken.None))!.Clients).NetworkId);
    }

    /// <summary>Commands from long ago are not wanted any more. How long ago has nothing to do with this machine's clock.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(5)]
    public async Task Only_old_commands_are_left_out_whatever_the_clock_of_the_server_says(int minutesAhead)
    {
        await _test.StartAsync();
        _proxy.TellClock("alpha", TimeSpan.FromMinutes(minutesAhead));
        _proxy.Happen("alpha", "player.joined", Ann());
        _proxy.Log("alpha", "  0:01 say;70;2;Ann;!old", TimeSpan.FromSeconds(90));
        _proxy.Log("alpha", "  0:02 say;70;2;Ann;said long ago", TimeSpan.FromSeconds(90));
        _proxy.Log("alpha", "  0:03 say;70;2;Ann;!recent", TimeSpan.FromSeconds(30));
        _proxy.Log("alpha", "  0:04 say;70;2;Ann;!new");
        Assert.Equal(["said long ago", "!recent", "!new"], (await EventsAsync()).Skip(1).Select(item => item.Data));
    }

    [Fact]
    public async Task A_command_runs_if_nothing_is_known_of_the_servers_clock()
    {
        await _test.StartAsync();
        _proxy["alpha"].ClockAhead = TimeSpan.FromHours(-2);
        _proxy.Log("alpha", "  0:04 say;70;2;Ann;!new");
        Assert.Equal("!new", Assert.Single(await EventsAsync()).Data);
    }

    [Fact]
    public async Task Players_the_game_has_no_id_for_are_told_apart_by_their_names()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", new PlayerJoined { Connection = 4, Id = "0", Name = "Bob", Slot = 1 });
        _proxy.Happen("alpha", "player.joined", new PlayerJoined { Connection = 5, Id = "0", Name = "Ann", Slot = 2 });
        _proxy.Log("alpha", "  0:02 say;0;2;Ann;hello");
        var events = await EventsAsync();
        Assert.Equal(["Bob", "Ann"], events.Take(2).Select(item => item.Origin.Name));
        Assert.NotEqual(events[0].Origin.NetworkId, events[1].Origin.NetworkId);
        Assert.Equal(events[1].Origin.NetworkId, events[2].Origin.NetworkId);
    }

    [Fact]
    public async Task Status_has_the_name_that_a_player_goes_by_now()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann());
        _proxy.Happen("alpha", "player.joined", new PlayerJoined { Connection = 6, Name = "Bot", Slot = 3, Bot = true });
        await EventsAsync();
        Assert.Equal(["Ann", "Bot"], await Names());
        _proxy.Tell("alpha", state => state.Players =
        [
            new Person { Connection = 5, Id = "70", Name = "Jeff", Slot = 2 }, new Person { Connection = 6, Name = "Other", Slot = 3, Bot = true }
        ]);
        await FakeNetwork.Until(() => _test.Link.Find("alpha")!.Latest!.Players.Count == 2);
        Assert.DoesNotContain(await EventsAsync(), item => item.Type == GameEvent.EventType.PreDisconnect);
        Assert.Equal(["Bot", "Jeff"], await Names()); // a bot is known by its name, so that stays

        _proxy.Tell("alpha", state => state.Players[0].Name = "");
        await FakeNetwork.Until(() => _test.Link.Find("alpha")!.Latest!.Players[0].Name == "");
        await EventsAsync();
        Assert.Equal(["Bot", "Jeff"], await Names());

        async Task<IEnumerable<string>> Names() =>
            (await Connection.GetStatusAsync(CancellationToken.None))!.Clients.Select(client => client.Name).Order();
    }

    [Fact]
    public async Task A_new_name_shows_at_once()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann());
        _proxy.Happen("alpha", "player.joined", new PlayerJoined { Connection = 6, Name = "Bot", Slot = 3, Bot = true });
        _proxy.Tell("alpha", state => state.Players = [new Person { Connection = 5, Id = "70", Name = "Ann", Slot = 2, Ping = 33 }, new Person { Connection = 6, Name = "Bot", Slot = 3, Bot = true }]);
        await EventsAsync();
        _proxy.Happen("alpha", "player.renamed", new PlayerRenamed { Connection = 5, Name = "Jeff" });
        _proxy.Happen("alpha", "player.renamed", new PlayerRenamed { Connection = 6, Name = "Other" }); // known by its name
        _proxy.Happen("alpha", "player.renamed", new PlayerRenamed { Connection = 99, Name = "Nobody" });
        _proxy.Log("alpha", "  0:02 say;70;2;Jeff;hello");
        var events = (await EventsAsync()).Where(item => item.Type != GameEvent.EventType.PreConnect).ToList();
        Assert.Equal([GameEvent.EventType.Update, GameEvent.EventType.Say], events.Select(item => item.Type));

        var ann = Alpha.Clients.Single(client => client.NetworkId == 70);
        (ann.State, ann.CurrentAlias.Name) = (EFClient.ClientState.Connected, "Ann");
        events[0].Owner = Alpha;
        await Alpha.ExecuteEvent(events[0]);
        Assert.Equal(("Jeff", 33), (ann.Name, ann.Ping));
    }

    [Fact]
    public async Task The_round_shows_and_what_another_plugin_knows_stays_if_the_server_does_not_say()
    {
        await _test.StartAsync();
        Alpha.RoundNumber = 3;
        Assert.Equal(3, await Round(0));
        Assert.Equal(7, await Round(7));
        Alpha.RoundNumber = null; // as at the start of a game by the log
        Assert.Equal(1, await Round(1));
        Assert.Null(await Round(0));

        async Task<int?> Round(uint round)
        {
            _proxy.Tell("alpha", state => state.Round = round);
            await FakeNetwork.Until(() => _test.Link.Find("alpha")!.Latest!.Round == round);
            await EventsAsync();
            await Connection.GetStatusAsync(CancellationToken.None);
            return Alpha.RoundNumber;
        }
    }

    // ---- who may do what ----

    private sealed class Recorded(string name, EFClient.Permission permission) : Command(new CommandConfiguration(), Utilities.CurrentLocalization.LocalizationIndex)
    {
        public int Runs { get; private set; }
        public Recorded Prepare() { (Name, Alias, Permission) = (name, name, permission); return this; }
        public override Task ExecuteAsync(GameEvent gameEvent) { Runs++; return Task.CompletedTask; }
    }

    /// <summary>Has IW4MAdmin deal with a command as it does with any other. The id belongs to an owner</summary>
    private async Task<(int Runs, List<string> Told)> UseAsync(GameEvent typed, string name = "power", EFClient.Permission permission = EFClient.Permission.Moderator)
    {
        var command = new Recorded(name, permission).Prepare();
        var forEveryone = new CommandConfiguration { Commands = { ["RequestTokenCommand"] = new CommandProperties { MinimumPermission = EFClient.Permission.User } } };
        IManagerCommand[] real = [new OwnerCommand(new CommandConfiguration(), Texts), new RequestTokenCommand(forEveryone, Texts),
            new IW4MAdmin.Application.Commands.ReadMessageCommand(new CommandConfiguration(), Texts, null!, null!),
            new IW4MAdmin.Plugins.Stats.Commands.ResetStats(new CommandConfiguration(), Texts, null!, null!)];
        _test.Manager.Usable = [command, .. real.Where(item => item.Name == name)];
        _test.Manager.Told = [];
        typed.Owner = Alpha;
        typed.Origin = new EFClient { ClientId = 7, NetworkId = 70, ClientNumber = 2, Level = EFClient.Permission.Owner, CurrentServer = Alpha, CurrentAlias = new Data.Models.EFAlias { Name = "Ann" } };
        await Alpha.ExecuteEvent(typed);
        return (command.Runs, _test.Manager.Told);
    }

    private static SharedLibraryCore.Localization.TranslationLookup Texts => Utilities.CurrentLocalization.LocalizationIndex;

    private async Task<GameEvent> TypeAsync(string text)
    {
        _proxy.Log("alpha", $"  0:02 say;70;2;Ann;{text}");
        return (await EventsAsync()).Last(item => item.Type == GameEvent.EventType.Command);
    }

    private async Task StartWithAsync(params Person[] players)
    {
        await _test.StartAsync();
        await _test.Groups.OnLoad(Alpha.Manager, CancellationToken.None);
        foreach (var player in players) _proxy.Happen("alpha", "player.joined", new PlayerJoined { Connection = player.Connection, Id = player.Id, Name = player.Name, Slot = player.Slot });
        await SayWhoIsOnAsync(players);
    }

    private async Task SayWhoIsOnAsync(params Person[] players)
    {
        _proxy.Tell("alpha", state => state.Players = [.. players]);
        await FakeNetwork.Until(() => _test.Link.Find("alpha")!.Latest!.Players.Select(player => (player.Connection, player.Confirmed)).SequenceEqual(players.Select(player => (player.Connection, player.Confirmed))));
    }

    private static Person Claiming(bool isConfirmed, ulong visit = 5, uint slot = 2) => new() { Connection = visit, Id = "70", Name = "Ann", Slot = slot, Confirmed = isConfirmed };

    [Theory]
    [InlineData(true, "power", EFClient.Permission.Moderator, true)]
    [InlineData(false, "power", EFClient.Permission.Moderator, false)]
    [InlineData(false, "power", EFClient.Permission.Trusted, false)]
    [InlineData(false, "power", EFClient.Permission.User, true)] // what every player can do
    [InlineData(false, "owner", EFClient.Permission.User, false)]
    [InlineData(false, "requesttoken", EFClient.Permission.User, false)] // the settings can give it to everyone
    [InlineData(false, "readmessage", EFClient.Permission.User, false)] // the messages and statistics are someone else's
    [InlineData(false, "resetstats", EFClient.Permission.User, false)]
    public async Task An_id_that_is_not_certain_gives_no_rights(bool isConfirmed, string name, EFClient.Permission permission, bool runs)
    {
        await StartWithAsync(Claiming(isConfirmed));
        var result = await UseAsync(await TypeAsync($"!{name}"), name, permission);
        Assert.Equal(runs ? 1 : 0, result.Runs);
        Assert.Equal(runs, !result.Told.Contains("SERVER_COMMANDS_INTERCEPTED"));
    }

    [Fact]
    public async Task Rights_come_and_go_with_what_the_network_says()
    {
        await StartWithAsync(); // the state with them in it is still to come
        _proxy.Happen("alpha", "player.joined", Ann());
        Assert.Equal(0, (await UseAsync(await TypeAsync("!power"))).Runs);
        await SayWhoIsOnAsync(Claiming(true));
        Assert.Equal(1, (await UseAsync(await TypeAsync("!power"))).Runs);
        await SayWhoIsOnAsync(Claiming(false));
        Assert.Equal(0, (await UseAsync(await TypeAsync("!power"))).Runs);
    }

    [Fact]
    public async Task Someone_with_the_id_of_an_admin_who_is_there_or_comes_next_gets_nothing_from_it()
    {
        await StartWithAsync(Claiming(true), Claiming(false, 6, 4));
        Assert.Equal(0, (await UseAsync(await TypeAsync("!power"))).Runs); // the log does not tell which of them it was

        _proxy.Happen("alpha", "player.left", new PlayerLeft { Connection = 5 });
        var typed = await TypeAsync("!power");
        _proxy.Happen("alpha", "player.left", new PlayerLeft { Connection = 6 });
        _proxy.Happen("alpha", "player.joined", Ann(8));
        await SayWhoIsOnAsync(Claiming(true, 8));
        await EventsAsync();
        Assert.Equal(0, (await UseAsync(typed)).Runs);
        Assert.Equal(1, (await UseAsync(await TypeAsync("!power"))).Runs);
    }

    /// <summary>Such as from the web front, where people have logged in.</summary>
    [Fact]
    public async Task What_was_not_typed_in_the_game_has_nothing_to_do_with_it()
    {
        await StartWithAsync(Claiming(false));
        Assert.Equal(1, (await UseAsync(new GameEvent { Type = GameEvent.EventType.Command, Data = "!power", IsRemote = true })).Runs);
        Assert.Equal(0, (await UseAsync(new GameEvent { Type = GameEvent.EventType.Command, Data = "!power", Source = GameEvent.EventSource.Log })).Runs);

        await _test.Groups.OnUnload(Alpha.Manager, CancellationToken.None);
        Assert.Empty(_test.Manager.Interceptors);
    }

    // ---- what is asked and told ----

    [Fact]
    public async Task Status_says_who_is_on_and_what_is_played()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann());
        _proxy.Tell("alpha", state => state.Players = [new Person { Connection = 5, Id = "70", Name = "Ann", Slot = 2, Ping = 33, Score = -4 }]);
        await EventsAsync();
        var status = (await Connection.GetStatusAsync(CancellationToken.None))!;
        Assert.Equal(("mp_raid", "tdm", 18, "alpha"), (status.Map, status.GameType, status.MaxClients, status.Hostname));
        var ann = Assert.Single(status.Clients);
        Assert.Equal((33, -4, 2), (ann.Ping, ann.Score, ann.ClientNumber));

        _proxy.Tell("alpha", state => state.Online = false);
        await FakeNetwork.Until(() => _test.Link.Find("alpha")!.Latest!.Online == false);
        await Assert.ThrowsAsync<NetworkException>(() => Connection.GetStatusAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Commands_go_by_the_players_visit_and_are_no_error_once_they_have_left()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann(5));
        _proxy.Happen("alpha", "player.left", new PlayerLeft { Connection = 5 });
        _proxy.Happen("alpha", "player.joined", Ann(6));
        await EventsAsync();
        var client = new EFClient { NetworkId = 70, ClientNumber = 2, CurrentServer = Alpha };
        await Connection.TellAsync(client, "hi caf\u00e9", CancellationToken.None);
        await Connection.KickAsync(client, "enough", CancellationToken.None);
        await Connection.SayAsync("all", CancellationToken.None);
        Assert.Equal(["tell", "kick", "say"], _proxy.Received.Select(item => item.Type));
        var tell = _proxy.Received.First().Message.Read<PlayerCommand>();
        Assert.Equal((6ul, "hi caf\u00e9"), (tell.Connection, Encoding.Latin1.GetString(tell.Text)));

        await Connection.TellAsync(new EFClient { NetworkId = 71, CurrentServer = Alpha }, "hi", CancellationToken.None);
        Assert.Equal(3, _proxy.Received.Count);
    }

    /// <summary>The answer can come before the event that says so.</summary>
    [Fact]
    public async Task Who_the_server_says_is_not_there_has_left()
    {
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann(5));
        await EventsAsync();
        var ann = new EFClient { NetworkId = 70, ClientNumber = 2, CurrentServer = Alpha };
        _proxy.Answer = _ => new Result { Outcome = Outcome.Failed, Reason = "gone", Cause = Cause.NotHere };
        await Connection.TellAsync(ann, "hi", CancellationToken.None);
        await Connection.KickAsync(ann, "enough", CancellationToken.None);
        Assert.Null(await Connection.GetPlayerSettingsAsync(ann, CancellationToken.None));
        Assert.Equal(3, _proxy.Received.Count);

        _proxy.Answer = _ => new Result { Outcome = Outcome.Failed, Reason = "no", Cause = (Cause)99 };
        await Assert.ThrowsAsync<CommandRefusedException>(() => Connection.KickAsync(ann, "enough", CancellationToken.None));
    }

    [Fact]
    public async Task How_a_players_game_is_set_up_can_be_asked()
    {
        var told = new PlayerSettings { Connection = 5, Settings = new() { ["rate"] = "25000", ["Rate"] = "25000", ["cg_predictItems"] = "caf\u00e9" } };
        _proxy.Answer = _ => new Result { Output = Envelope.Write(told) };
        await _test.StartAsync();
        _proxy.Happen("alpha", "player.joined", Ann(5));
        await EventsAsync();
        var ann = new EFClient { NetworkId = 70, ClientNumber = 2, CurrentServer = Alpha };
        var settings = (await Connection.GetPlayerSettingsAsync(ann, CancellationToken.None))!;
        Assert.Equal(("25000", "caf\u00e9"), (settings["RATE"], settings["cg_predictitems"]));
        var asked = Assert.Single(_proxy.Received);
        Assert.Equal(("alpha", "player.settings", 5ul), (asked.Server, asked.Type, asked.Message.Read<PlayerCommand>().Connection));

        told.Settings.Clear(); // a game that does not tell
        Assert.Null(await Connection.GetPlayerSettingsAsync(ann, CancellationToken.None));
        Assert.Null(await Connection.GetPlayerSettingsAsync(new EFClient { NetworkId = 71, CurrentServer = Alpha }, CancellationToken.None));
        Assert.Equal(2, _proxy.Received.Count);

        _proxy.Answer = _ => new Result { Outcome = Outcome.Failed, Reason = "this server cannot do that" };
        await Assert.ThrowsAnyAsync<NetworkException>(() => Connection.GetPlayerSettingsAsync(ann, CancellationToken.None));
    }

    [Theory]
    [InlineData("^1Ann", "rate=25000 cl_voice=1")]
    [InlineData("Annabel", null)] // the game looks for a part of the name
    public async Task How_a_players_game_is_set_up_can_be_asked_over_rcon_too(string found, string? expected)
    {
        await _test.StartAsync();
        var parser = new BaseRConParser(NullLogger<BaseRConParser>.Instance, GroupTests.Regexes());
        parser.Configuration.DumpuserCommandFormat = "dumpuser {1}";
        Alpha.RconParser = parser;
        var rcon = new Printing("userinfo", "--------", $"name                {found}", "rate                25000", "cl_voice            1",
            "ip                  1.2.3.4", "qport               5", "XUID                70", "xnaddr              0102", "challenge           9", "password            x");
        var ann = new EFClient { NetworkId = 70, ClientNumber = 2, CurrentServer = Alpha, CurrentAlias = new Data.Models.EFAlias { Name = "Ann" } };

        var settings = await new RConServerConnection(Alpha, rcon).GetPlayerSettingsAsync(ann, CancellationToken.None);
        Assert.Equal("dumpuser Ann", rcon.Asked);
        Assert.Equal(expected, settings is null ? null : string.Join(' ', settings.Select(pair => $"{pair.Key}={pair.Value}")));
    }

    internal sealed class Printing(params string[] lines) : IRConConnection
    {
        public string? Asked { get; private set; }
        public TimeSpan? LastRtt => null;

        public Task<string[]> SendQueryAsync(StaticHelpers.QueryType type, string parameters = "", CancellationToken token = default,
            Action<DateTime>? onPacketSent = null)
        {
            Asked = parameters;
            return Task.FromResult(lines);
        }

        public void SetConfiguration(IRConParser config)
        {
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task Settings_can_be_read_and_set()
    {
        _proxy["alpha"].State.Dvars["gamename"] = "T6";
        _proxy.Answer = message => new Result { Output = message.Type == "dvar.get" && Encoding.Latin1.GetString(message.Read<TextCommand>().Text) == "sv_maxclients" ? "18"u8.ToArray() : [] };
        await _test.StartAsync();
        Assert.Equal("T6", (await Connection.GetDvarAsync<string>("gamename", null, CancellationToken.None)).Value); // came along with the state
        Assert.Empty(_proxy.Received);
        Assert.Equal(18, (await Connection.GetDvarAsync("sv_maxclients", 0, CancellationToken.None)).Value);
        Assert.Equal(7, (await Connection.GetDvarAsync("nope", 7, CancellationToken.None)).Value);
        await Assert.ThrowsAsync<DvarException>(() => Connection.GetDvarAsync<Version>("nope", null, CancellationToken.None));
        await Alpha.SetDvarAsync("g_x", "two words");
        var set = _proxy.Received.Last().Message.Read<SetDvar>();
        Assert.Equal(("g_x", "two words"), (set.Name, Encoding.Latin1.GetString(set.Value)));
    }

    /// <summary>As plugins do that know nothing of any of this.</summary>
    [Fact]
    public async Task Rcon_used_directly_reaches_the_server_too()
    {
        _proxy.Answer = _ => new Result { Output = "one\ntwo\n"u8.ToArray() };
        await _test.StartAsync();
        Assert.Equal(["one", "two"], await Connection.RemoteConnection.SendQueryAsync(StaticHelpers.QueryType.COMMAND, "status"));
        Assert.Equal("status", Encoding.Latin1.GetString(_proxy.Received.Last().Message.Read<TextCommand>().Text));
        await Connection.RemoteConnection.SendQueryAsync(StaticHelpers.QueryType.SET_DVAR, "a \"b\"");
        Assert.Equal("set a \"b\"", Encoding.Latin1.GetString(_proxy.Received.Last().Message.Read<TextCommand>().Text));
        Assert.Contains("mp_raid", (await Connection.RemoteConnection.SendQueryAsync(StaticHelpers.QueryType.GET_STATUS))[0]);
    }

    // ---- the connection ----

    [Fact]
    public async Task What_a_newer_proxy_says_besides_does_not_matter()
    {
        byte[] unknown = [0xC0, 0x0C, 0x01, 0xCA, 0x0C, 0x02, 0x68, 0x69]; // the fields 200 and 201
        await _test.StartAsync();
        var alpha = _proxy["alpha"];
        _proxy.Tell(new Envelope { Kind = (Kind)99, Server = "alpha", Type = "new", Body = [0xFF] });
        _proxy.Tell(new Envelope { Kind = Kind.Event, Type = "proxy.new", Start = 1, Sequence = 1, Body = [0xFF] });
        _proxy.Happen("alpha", "player.new", new Alive { Clock = 5 });
        alpha.State.Map = "mp_dig";
        _proxy.Tell(new Envelope { Kind = Kind.State, Server = "alpha", Start = alpha.Start, Sequence = alpha.Sequence, Body = [.. Envelope.Write(alpha.State), .. unknown] });
        _proxy.Happen("alpha", "player.joined", Ann());
        Assert.Equal("Ann", Assert.Single(await EventsAsync()).Origin.Name);
        Assert.Equal("mp_dig", (await Connection.GetStatusAsync(CancellationToken.None))!.Map);
        Assert.Single(_proxy.Came);
    }

    [Fact]
    public async Task A_command_whose_answer_was_lost_is_not_sent_again()
    {
        await _test.StartAsync();
        _proxy.Answer = _ => { _proxy.Cut(); return new Result(); };
        var error = await Assert.ThrowsAsync<NetworkException>(() => Connection.ExecuteCommandAsync("quit", CancellationToken.None));
        Assert.Contains("not known", error.Message);
        _proxy.Answer = _ => new Result();
        await FakeNetwork.Until(() => _proxy.Came.Count == 2 && _test.Link.IsConnected);
        await Task.Delay(200);
        Assert.Single(_proxy.Received);
    }

    [Fact]
    public async Task It_goes_on_where_it_was_after_a_break_and_after_a_restart()
    {
        var file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            Assert.True(LinkAddress.TryParse(_proxy.Line, out var address));

            using (var link = new NetworkLink(address, new SavedPositions(file, NullLogger.Instance), NullLogger.Instance))
            {
                link.Start();
                await link.WaitUntilReadyAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                Assert.Empty(_proxy.Came.Last().From); // new here, so from now on
                _proxy.Happen("alpha", "player.joined", Ann());
                _proxy.Log("alpha", "a");
                await FakeNetwork.Until(() => link.Find("alpha")!.Received.Sequence == 2);
                await TestNetwork.ReadAsync(link.Find("alpha")!);
                _proxy.Cut();
                await FakeNetwork.Until(() => _proxy.Came.Count == 2);
                Assert.Equal((_proxy["alpha"].Start, 2ul), (_proxy.Came.Last().From[0].Start, _proxy.Came.Last().From[0].Sequence));
            }

            using var next = new NetworkLink(address, new SavedPositions(file, NullLogger.Instance), NullLogger.Instance);
            next.Start();
            await next.WaitUntilReadyAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(2ul, _proxy.Came.Last().From[0].Sequence);
            _proxy.Happen("alpha", "player.left", new PlayerLeft { Connection = 5 }); // who was on before is still known
            await FakeNetwork.Until(() => next.Find("alpha")!.Received.Sequence == 3);
            Assert.Equal([typeof(PlayerJoined), typeof(Departure)], (await TestNetwork.ReadAsync(next.Find("alpha")!)).Select(item => item.GetType()));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Another_proxy_is_told_nothing_and_named_as_the_reason()
    {
        Assert.True(LinkAddress.TryParse(_proxy.Line.Replace(_proxy.Fingerprint, new string('x', 43)), out var address));
        using var link = new NetworkLink(address, new SavedPositions(null, NullLogger.Instance), NullLogger.Instance);
        link.Start();
        var error = await Assert.ThrowsAsync<NetworkException>(() => link.WaitUntilReadyAsync(TimeSpan.FromSeconds(3), CancellationToken.None));
        Assert.Contains("key was changed", error.Message);
        Assert.DoesNotContain("a-secret", error.Message);
        Assert.Empty(_proxy.Came);
    }

    [Theory]
    [InlineData("plulocity://h:1/{0}.s", true)]
    [InlineData(" plulocity://h:1/{0}.s,plulocity://h:1/{1}.t \n", true)]
    [InlineData("plulocity://h:1/{0}", false)]
    [InlineData("plulocity://h/{0}.s", false)]
    [InlineData("h:1/{0}.s", false)]
    [InlineData("plulocity://h:1/abc.s", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Reads_the_line_as_people_paste_it(string? line, bool isRight)
    {
        Assert.Equal(isRight, LinkAddress.TryParse(line is null ? null : string.Format(line, new string('a', 43), new string('b', 43)), out var address));
        Assert.Equal(isRight ? "h:1" : null, address?.ToString());
    }
}
