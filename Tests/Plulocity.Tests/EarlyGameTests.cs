using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using IW4MAdmin.Application.EventParsers;
using IW4MAdmin.Application.Plugin.CSharpScript;
using IW4MAdmin.Application.RConParsers;
using IW4MAdmin.Plugins.Plulocity.Services;
using Integrations.Cod;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events.Game;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Interfaces;
using Xunit;

namespace Plulocity.Tests;

/// <summary>Call of Duty, United Offensive, and Call of Duty 2 with and without CoD2x, by what their servers really print.</summary>
[Collection("Shares the global translations and events")]
public class EarlyGameTests
{
    private const string Version1 = "COD MP 1.5 build 650 Nov 15 2004 10:34:24 linux-i386";
    private const string VersionUo = "CODUO MP 1.51 build 1466 Feb 10 2005 15:43:53 linux-i386";
    private const string Version2 = "CoD2 MP 1.3 build pc_1.3_1_1 Mon May 01 2006 05:05:43PM linux-i386";
    private const string Version2X = "CoD2 MP 1.4.6.8 build by eyza Apr  7 2026 11:57:33 linux-i386";
    private const string Header = "num score ping guid   name            lastmsg address               qport rate";
    private const string Line = "--- ----- ---- ------ --------------- ------- --------------------- ----- -----";

    public EarlyGameTests() => Utilities.CurrentLocalization ??= new SharedLibraryCore.Localization.Layout(new Dictionary<string, string>());

    /// <summary>The script plugin as IW4MAdmin loads it, found by what the proxy calls the game</summary>
    private static async Task<(BaseRConParser, BaseEventParser)> ParsersAsync(string game)
    {
        var name = ((Dictionary<string, string>)typeof(ManagedServers).GetField("Parsers", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)[game];
        var file = Path.Combine(Check.RepositoryRoot, "Plugins", "ScriptPlugins", game switch { "cod1" => "ParserCoD1.cs", "coduo" => "ParserCoDUO.cs", _ => "ParserCoD2.cs" });
        var script = await new CsPluginCompiler(NullLogger<CsPluginCompiler>.Instance).CompileFromFile(file, new CsPluginLoadContext());
        var definition = (IParserDefinition)Activator.CreateInstance(script.GetTypes().Single(type => type.IsAssignableTo(typeof(IParserDefinition))))!;
        Assert.Equal(name, definition.Name);
        var rcon = new BaseRConParser(NullLogger<BaseRConParser>.Instance, GroupTests.Regexes());
        var log = new BaseEventParser(GroupTests.Regexes(), NullLogger.Instance, new ApplicationConfiguration(), null!);
        definition.Configure(rcon, log);
        return (rcon, log);
    }

    [Theory]
    [InlineData("cod1", Server.Game.IW1, Version1, "main")]
    [InlineData("coduo", Server.Game.UO, VersionUo, "uo")]
    [InlineData("cod2", Server.Game.IW2, Version2, "main")]
    [InlineData("cod2x", Server.Game.IW2, Version2X, "main")]
    public async Task Each_is_told_by_its_version(string game, Server.Game expected, string version, string directory)
    {
        var (rcon, log) = await ParsersAsync(game);
        Assert.Equal((expected, expected, expected, directory), (rcon.GameName, log.GameName, Utilities.GetGame(version), log.Configuration.GameDirectory));
        Assert.Equal(expected.ToString(), ((Data.Models.Reference.Game)expected).ToString());
        Assert.Equal(game != "cod2x", rcon.Version == version && log.Version == version);
        var printed = game is "cod1" or "coduo"
            ? new[] { $"\"version\" is:\"{version}^7\" default:\"{version}^7\"" }
            : [$"\"version\" is: \"{version}^7\" default: \"^7\"", "  Domain is any text"];
        Assert.Equal(version, (await rcon.GetDvarAsync<string>(new LinkTests.Printing(printed), "version")).Value);
    }

    [Theory]
    [InlineData("cod1", "\"g_password\" is:\"^7\" default:\"^7\"", null)]
    [InlineData("coduo", "\"fs_basegame\" is:\"uo^7\" default:\"uo^7\"", "uo")]
    [InlineData("cod1", "\"sv_maxclients\" is:\"20^7\" default:\"20^7\"", "20")]
    [InlineData("cod2", "\"sv_maxclients\" is: \"20^7\" default: \"20^7\"\n  Domain is any integer from 1 to 64", "20")]
    [InlineData("cod2", "\"g_password\" is: \"^7\" default: \"^7\"\n  Domain is any text", null)]
    public async Task Settings_are_read(string game, string printed, string? value) => Assert.Equal(value,
        (await (await ParsersAsync(game)).Item1.GetDvarAsync<string>(new LinkTests.Printing(printed.Split('\n')), "x")).Value);

    [Theory]
    [InlineData("cod1", "  0     0    3 2157264 Amos^7                 50 10.10.1.20:28960      19671 99999", 2157264, 3, "10.10.1.20", 19671)]
    [InlineData("coduo", "  0     0    3 998485 Amos^7                 50 10.10.1.20:-13872      19671 99999", 998485, 3, "10.10.1.20", 19671)]
    [InlineData("cod1", "  0     0 CNCT 2157264 Amos^7                 50 10.10.1.20:28960      19671 99999", 2157264, 999, "10.10.1.20", 19671)]
    [InlineData("cod1", "  0     0    3 2157264 Amos^7                 50 170.100.100.100:-1387219671 99999", 2157264, 3, "170.100.100.100", 19671)]
    [InlineData("cod2", "  0    -2    3 1069263 Amos^7                 50 10.10.1.20:28960      19671 99999", 1069263, 3, "10.10.1.20", 19671)]
    [InlineData("cod2x", "  0     0    3 -35398866 Amos^7                 50 10.10.1.20:28960      -1967 99999", 4259568430, 3, "10.10.1.20", -1967)]
    [InlineData("cod2x", "  0     0    3 -35398866 Amos^7                 50 170.100.100.100:-1387219671 99999", 4259568430, 3, "170.100.100.100", 19671)]
    public async Task Status_says_who_is_on(string game, string line, long id, int ping, string address, int port)
    {
        var status = await (await ParsersAsync(game)).Item1.GetStatusAsync(new LinkTests.Printing("map: mp_carentan", Header, Line, line));
        Assert.Equal("mp_carentan", status.Map);
        var client = Assert.Single(status.Clients);
        Assert.Equal((id, "Amos", ping, address, port, false), (client.NetworkId, client.Name, client.Ping, client.IPAddressString,
            client.GetAdditionalProperty<int>("QPort"), client.IsBot));
    }

    /// <summary>Status puts it after each name, also after one that ends with it already, and the log does not.</summary>
    [Theory]
    [InlineData("Amos", "Amos")]
    [InlineData("^1Amos", "^1Amos")]
    [InlineData("Amos^7", "Amos")]
    [InlineData("^7Amos ^7", "^7Amos")]
    public async Task A_name_is_the_same_in_status_and_log(string name, string expected)
    {
        var (rcon, log) = await ParsersAsync("cod1");
        var status = await rcon.GetStatusAsync(new LinkTests.Printing("map: mp_carentan", Header, Line,
            $"  0     0    3 2157264 {name}^7                 50 10.10.1.20:28960      19671 99999"));
        Assert.Equal(expected, Assert.Single(status.Clients).Name);
        Assert.Equal(expected, Assert.IsType<ClientMessageEvent>(log.GenerateGameEvent($"  1:07 say;2157264;0;{name};\u0015Hello")).ClientName);
    }

    [Theory]
    [InlineData("cod1")]
    [InlineData("coduo")]
    [InlineData("cod2")]
    [InlineData("cod2x")]
    public async Task Players_without_an_id_are_not_one_and_the_same(string game)
    {
        var (rcon, log) = await ParsersAsync(game);
        var clients = (await rcon.GetStatusAsync(new LinkTests.Printing("map: mp_carentan", Header, Line,
            "  0     0    3 0 Amos^7                 50 10.10.1.20:28960      19671 99999",
            "  1     0    3 0 Jeff^7                 50 10.10.1.21:28960      19671 99999",
            "  2     0 ZMBI 0 Gone^7                 50 10.10.1.22:28960      19671 99999"))).Clients;
        Assert.Equal(2, clients.Select(client => client.NetworkId).Distinct().Count());
        Assert.Equal(clients[1].NetworkId, log.GenerateGameEvent("  1:02 say;0;1;Jeff;\u0015Hello").Origin.NetworkId);
    }

    [Theory]
    [InlineData("cod1", "2157264", 2157264)]
    [InlineData("coduo", "998485", 998485)]
    [InlineData("cod2", "1069263", 1069263)]
    [InlineData("cod2x", "-35398866", 4259568430)]
    public async Task The_log_is_read(string game, string id, long networkId)
    {
        var (_, parser) = await ParsersAsync(game);
        var join = Assert.IsType<ClientEnterMatchEvent>(parser.GenerateGameEvent($"  0:05 J;{id};0;Unknown Soldier"));
        Assert.Equal((networkId, 0, "Unknown Soldier", 5L), (join.Origin.NetworkId, join.Origin.ClientNumber, join.Origin.Name, join.GameTime));
        var quit = Assert.IsType<ClientExitMatchEvent>(parser.GenerateGameEvent($" 20:10 Q;{id};0;Jeff"));
        Assert.Equal((networkId, 1210L), (quit.Origin.NetworkId, quit.GameTime));

        foreach (var type in new[] { "say", "sayteam" })
        {
            var said = Assert.IsType<ClientMessageEvent>(parser.GenerateGameEvent($"  1:07 {type};{id};0;Amos;\u0015CoD2 Steam join."));
            Assert.Equal((networkId, "Amos", 0, "CoD2 Steam join.", type == "sayteam"), (said.Origin.NetworkId, said.ClientName, said.ClientSlotNumber, said.Data, said.IsTeamMessage));
        }

        Assert.Equal("!help", Assert.IsType<ClientCommandEvent>(parser.GenerateGameEvent($"  1:07 say;{id};0;Amos;\u0015!help")).Data);
        var hurt = Assert.IsType<ClientDamageEvent>(parser.GenerateGameEvent(
            $"  1:07 D;{id};0;allies;Jeff;{id};0;allies;Jeff;fraggrenade_mp;85;MOD_GRENADE_SPLASH;none"));
        Assert.Equal((networkId, networkId, "fraggrenade_mp", 85, "none"), (hurt.Origin.NetworkId, hurt.Target.NetworkId, hurt.WeaponName, hurt.Damage, hurt.HitLocation));
        var kill = Assert.IsType<ClientKillEvent>(parser.GenerateGameEvent(
            $"  1:07 K;{id};0;allies;Jeff;{id};0;allies;Jeff;fraggrenade_mp;85;MOD_GRENADE_SPLASH;none"));
        Assert.Equal((networkId, "MOD_GRENADE_SPLASH"), (kill.Origin.NetworkId, kill.MeansOfDeath));

        var start = Assert.IsType<MatchStartEvent>(parser.GenerateGameEvent(@"  0:00 InitGame: \g_gametype\tdm\mapname\mp_harbor\sv_maxclients\20"));
        Assert.Equal("mp_harbor", ((Dictionary<string, string>)start.Extra)["mapname"]);
        Assert.IsType<MatchEndEvent>(parser.GenerateGameEvent("  9:59 ShutdownGame:"));
    }

    [Theory]
    [InlineData("cod1")]
    [InlineData("coduo")]
    [InlineData("cod2")]
    public async Task Commands_are_written_as_the_game_wants_them(string game)
    {
        var (rcon, _) = await ParsersAsync(game);
        Assert.Equal("clientkick 3", string.Format(rcon.Configuration.CommandPrefixes.Kick, 3, "a reason"));
        Assert.Equal("tell 3 hello", string.Format(rcon.Configuration.CommandPrefixes.Tell, 3, "hello"));
        Assert.Equal(game != "cod2", rcon.Configuration.FloodProtectInterval >= 800);
        var printing = new LinkTests.Printing("userinfo for client 3", "--------", "name                Amos", "rate                25000");
        Assert.Equal(["name", "rate"], (await rcon.GetClientUserInfoAsync(printing, 3))!.Keys.Order());
        Assert.Equal("dumpuser 3", printing.Asked);
    }

    /// <summary>One that does not exist gets an answer with nothing in it, which must not be waited for or tried again.</summary>
    [Fact]
    public async Task A_setting_that_does_not_exist_is_an_empty_answer()
    {
        var (rcon, _) = await ParsersAsync("cod1");
        using var game = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var asked = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var question = await game.ReceiveAsync();
                asked++;
                await game.SendAsync(Encoding.Latin1.GetBytes("\u00ff\u00ff\u00ff\u00ffprint\n"), question.RemoteEndPoint);
            }
        });
        using var connection = new CodRConConnection((IPEndPoint)game.Client.LocalEndPoint!, "secret", NullLogger<CodRConConnection>.Instance,
            Encoding.Latin1, 3);
        connection.SetConfiguration(rcon);
        await Assert.ThrowsAsync<DvarException>(() => rcon.GetDvarAsync<string>(connection, "_website"));
        Assert.Equal("none", (await rcon.GetDvarAsync(connection, "_website", "none")).Value);
        Assert.Equal(2, asked);
    }

    [Fact]
    public void All_have_names_for_their_maps_and_game_types()
    {
        var settings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(Check.RepositoryRoot, "Application", "DefaultSettings.json")))!;

        foreach (var (game, maps, types) in new[] { ("IW1", 16, 6), ("UO", 27, 9), ("IW2", 15, 5) })
        {
            Assert.Equal(maps, Names("Maps", game).Distinct().Count());
            Assert.Equal(types, Names("Gametypes", game).Distinct().Count());
        }

        IEnumerable<string> Names(string list, string game) => settings[list]!.AsArray().Single(item => (string)item!["Game"]! == game)![list]!
            .AsArray().Select(item => (string)item!["Name"]!);
    }
}
