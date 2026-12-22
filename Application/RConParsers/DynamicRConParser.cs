using Microsoft.Extensions.Logging;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Application.RConParsers
{
    /// <summary>
    /// RCon parser configured by a script plugin.
    /// </summary>
    internal sealed class DynamicRConParser(ILogger<DynamicRConParser> logger, IParserRegexFactory parserRegexFactory)
        : BaseRConParser(logger, parserRegexFactory)
    {
        public bool SupportsArenaLobby { get; set; }
    }
}
