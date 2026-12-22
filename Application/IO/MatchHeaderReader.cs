using System.Collections.Generic;
using System.Threading.Tasks;
using SharedLibraryCore;
using SharedLibraryCore.Events.Game;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Application.IO;

// BOIII can keep the clock running across maps and repeat InitGame between rounds.
// Parsers are shared by multiple servers, so track match boundaries per log reader.
internal sealed class MatchHeaderReader(IGameLogReader reader) : IGameLogReader
{
    private (string Map, string Mode, long? StartTime)? _match;
    private long _lastTime;

    public long Length => reader.Length;
    public int UpdateInterval => reader.UpdateInterval;

    public async Task<IEnumerable<GameEvent>> ReadEventsFromLog(long fileSizeDiff, long startPosition, Server server)
    {
        var events = await reader.ReadEventsFromLog(fileSizeDiff, startPosition, server);
        var result = new List<GameEvent>();
        foreach (var gameEvent in events)
        {
            if (gameEvent is MatchEndEvent || gameEvent.GameTime < _lastTime)
            {
                _match = null;
            }

            _lastTime = gameEvent.GameTime ?? _lastTime;

            if (gameEvent is MatchStartEvent start &&
                start.SessionData.TryGetValue("mapname", out var map) &&
                start.SessionData.TryGetValue("g_gametype", out var mode))
            {
                // A classic and a semicolon header can describe the same start. In single-round
                // modes a later header can also be a full reload without an intervening ExitLevel.
                var singleRound = mode is "tdm" or "dm" or "zclassic";
                if (_match is { } previous && previous.Map == map && previous.Mode == mode &&
                    (previous.StartTime == start.GameTime || !singleRound))
                {
                    continue;
                }

                _match = (map, mode, start.GameTime);
            }

            result.Add(gameEvent);
        }

        return result;
    }
}
