#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.1.6.1

using SharedLibraryCore;
using SharedLibraryCore.Interfaces;

/// <summary>
/// BOIII (Black Ops 3) parser. Ported from the legacy ParserBOIII.js Jint script.
/// </summary>
public class ParserBOIII : IParserDefinition
{
    public string Name => "BOIII Parser";

    public void Configure(IRConParser rconParser, IEventParser eventParser)
    {

        const string version = "[local] ship win64 CODBUILD8-764 (3421987) Mon Dec 16 10:44:20 2019 10d27bef";

        var rcon = rconParser.Configuration;
        // A bot's name that fills its column has no space before the address
        rcon.Status.Pattern =
            @"^ *([0-9]+) +-?([0-9]+) +((?:[A-Z]+|[0-9]+)) +((?:[a-z]|[0-9]){8,32}|(?:[a-z]|[0-9]){8,32}|bot[0-9]+|(?:[0-9]+)) *(.{0,32})(?: +|(?=0\.0\.0\.0:))(\d{1,3}\.\d{1,3}\.\d{1,3}.\d{1,3}|loopback|unknown|0+.0+)(?:\:-?\d{1,5})? +(-*[0-9]+) *$";
        rcon.StatusHeader.Pattern = "num +score +ping +xuid +name +address +qport *";
        rcon.CommandPrefixes.Kick = "clientkick {0}"; // clientkick_for_reason fails over rcon
        rcon.CommandPrefixes.Ban = "clientkick {0}";
        rcon.CommandPrefixes.TempBan = "clientkick_for_reason {0} \"{1}\"";
        rcon.CommandPrefixes.RConResponse = "ÿÿÿÿ(" + (char)0x01 + "|print) ?";
        rcon.GametypeStatus.Pattern = "Gametype: (.+)";

        // BOIII-specific color mappings
        rcon.ColorCodeMapping["Orange"] = "^9";

        // BOIII does not have a dedicated grey color.
        // Fall back to white instead.
        rcon.ColorCodeMapping["Grey"] = rcon.ColorCodeMapping["White"];

        // T7x has the map in "Map:". On Ezz BOIII that line is empty, which \S skips, and "map:" has it
        rcon.MapStatus.Pattern = @"^[Mm]ap: *(\S+)";
        rcon.CommandPrefixes.RConGetInfo = null; // disables this, because it's useless on T7/BOIII
        rcon.ServerNotRunningResponse =
            "this is here to prevent a hibernating server from being detected as not running";
        rcon.DefaultRConPort = 27017;
        rcon.LobbyModes.UnionWith(["arena", "mp", "zm", "cp", "cpzm", "fr", "doa"]);

        rcon.OverrideDvarNameMapping.Add("sv_hostname", "live_steam_server_name");
        rcon.OverrideDvarNameMapping.Add("g_password", "live_steam_server_password");
        rcon.DefaultDvarValues.Add("sv_running", "1");
        rcon.DefaultDvarValues.Add("g_gametype", "");
        rcon.DefaultDvarValues.Add("fs_basepath", "");
        rcon.DefaultDvarValues.Add("fs_basegame", "");
        rcon.DefaultDvarValues.Add("fs_homepath", "");
        rcon.DefaultDvarValues.Add("fs_game", "");

        rcon.Status.AddMapping(ParserRegex.GroupType.RConIpAddress, 6);
        rcon.GametypeStatus.AddMapping(ParserRegex.GroupType.RConStatusGametype, 1);

        rconParser.Version = version;
        rconParser.GameName = Server.Game.T7;
        rconParser.CanGenerateLogPath = false;

        eventParser.Version = version;
        eventParser.GameName = Server.Game.T7;
        eventParser.Configuration.GameDirectory = "usermaps";
        eventParser.Configuration.HasSlotNumberedBots = true;

        // BOIII logs "InitGame: map mp_apartments; gametype koth;" instead of a dvar dump.
        eventParser.Configuration.RoundBasedGameTypes.UnionWith(["sd", "ctf", "ball", "dom", "escort", "dem"]);
        var mapChange = eventParser.Configuration.MapChange;
        mapChange.Pattern = @"^InitGame:\s*(?:\\.*|map\s+([^\s;]+)\s*;\s*gametype\s+([^\s;]+)\s*;)$";
        mapChange.AddMapping(ParserRegex.GroupType.RConStatusMap, 1);
        mapChange.AddMapping(ParserRegex.GroupType.RConStatusGametype, 2);

        eventParser.Configuration.Say.Pattern = @"^(chat|chatteam);(?:[0-9]+);([a-f0-9]+);([0-9]+);(.+);(.*)$";

        // T7x logs joins and quits with 0 as the guid, which would be someone else than the player in status
        eventParser.Configuration.Join.Pattern = @"^(J);([A-Fa-f0-9]{2,32}|bot[0-9]+);([0-9]+);(.*)$";
        eventParser.Configuration.Quit.Pattern = @"^(Q);([A-Fa-f0-9]{2,32}|bot[0-9]+);([0-9]+);(.*)$";

    }
}
