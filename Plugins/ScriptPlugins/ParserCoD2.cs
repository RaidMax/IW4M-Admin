#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.1.6.1

using System.Globalization;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;

/// <summary>
/// Call of Duty 2 parser, with and without CoD2x.
/// </summary>
public class ParserCoD2 : IParserDefinition
{
    public string Name => "Call of Duty 2 Parser";

    public void Configure(IRConParser rconParser, IEventParser eventParser)
    {

        const string version = "CoD2 MP 1.3 build pc_1.3_1_1 Mon May 01 2006 05:05:43PM linux-i386";

        var rcon = rconParser.Configuration;
        // clientkick does not take a reason
        rcon.CommandPrefixes.Kick = "clientkick {0}";
        rcon.CommandPrefixes.Ban = "clientkick {0}";
        rcon.CommandPrefixes.TempBan = "tempBanClient {0}";
        rcon.CommandPrefixes.RConResponse = "ÿÿÿÿprint\n";
        // the ids that CoD2x gives can be negative
        rcon.Status.Pattern =
            @"^ *([0-9]+) +-?([0-9]+) +((?:[A-Z]+|[0-9]+)) +(-?[0-9]+) +(.{0,32}) +([0-9]+) +(\d+\.\d+\.\d+.\d+\:-*\d{1,5}|0+.0+:-*\d{1,5}|loopback|unknown|bot)(?: +|(?=-)|(?<=:-\d{5})(?=\d))(-*[0-9]+) +([0-9]+) *$";
        rcon.Status.MetadataMapping["LastMsg"] = 6;
        rcon.Status.MetadataMapping["QPort"] = 8;
        rcon.Status.MetadataMapping["Rate"] = 9;
        rcon.GuidNumberStyle = NumberStyles.Integer;
        rcon.DefaultRConPort = 28960;
        rcon.DumpuserCommandFormat = "dumpuser {0}";
        rcon.EscapedQuote = "\\\\\"";

        rconParser.Version = version;
        rconParser.GameName = Server.Game.IW2;

        eventParser.Configuration.GuidNumberStyle = NumberStyles.Integer;
        eventParser.Configuration.GameDirectory = "main";
        eventParser.Version = version;
        eventParser.GameName = Server.Game.IW2;

    }
}
