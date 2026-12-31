#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.12.31.1-preview

using System.Globalization;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;

/// <summary>
/// Call of Duty: United Offensive parser.
/// </summary>
public class ParserCoDUO : IParserDefinition
{
    public string Name => "Call of Duty: United Offensive Parser";

    public void Configure(IRConParser rconParser, IEventParser eventParser)
    {

        const string version = "CODUO MP 1.51 build 1466 Feb 10 2005 15:43:53 linux-i386";

        var rcon = rconParser.Configuration;
        // clientkick does not take a reason
        rcon.CommandPrefixes.Kick = "clientkick {0}";
        rcon.CommandPrefixes.Ban = "clientkick {0}";
        rcon.CommandPrefixes.TempBan = "tempBanClient {0}";
        rcon.CommandPrefixes.RConResponse = "ÿÿÿÿprint\n";
        rcon.Dvar.Pattern = @"^""(.+)"" is: ?""(.+)?"" default: ?""(.+)?""(?:latched: ?""(.+)?"")? *(.+)?$";
        rcon.GuidNumberStyle = NumberStyles.Integer;
        rcon.DefaultRConPort = 28960;
        rcon.FloodProtectInterval = 1000; // it ignores commands that come sooner
        rcon.DumpuserCommandFormat = "dumpuser {0}";

        rconParser.Version = version;
        rconParser.GameName = Server.Game.UO;

        eventParser.Configuration.GuidNumberStyle = NumberStyles.Integer;
        eventParser.Configuration.GameDirectory = "uo";
        eventParser.Version = version;
        eventParser.GameName = Server.Game.UO;

    }
}
