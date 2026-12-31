using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using SharedLibraryCore;
using SharedLibraryCore.Events.Game;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Application.IO;

// BOIII can keep the clock running across maps and repeat InitGame between rounds.
// Parsers are shared by multiple servers, so track match boundaries per log reader.
internal sealed class MatchHeaderReader(IGameLogReader reader, ISet<string> roundBasedGameTypes) : IGameLogReader
{
    /// <summary>The same reader, unless the parser says that a game repeats its headers</summary>
    public static IGameLogReader Wrap(IGameLogReader reader, IEventParser eventParser) =>
        eventParser.Configuration.RoundBasedGameTypes is { Count: > 0 } modes ? new MatchHeaderReader(reader, modes) : reader;

    private (string Map, string Mode, long? StartTime)? _match;
    private long _lastTime;

    public async IAsyncEnumerable<GameEvent> ReadEventsAsync(Server server, [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var gameEvent in reader.ReadEventsAsync(server, token))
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
                // Two header formats can describe one start. Later headers are new matches
                // unless the parser identifies this mode as round-based.
                if (_match is { } previous && previous.Map == map && previous.Mode == mode &&
                    (previous.StartTime == start.GameTime || roundBasedGameTypes.Contains(mode)))
                {
                    continue;
                }

                _match = (map, mode, start.GameTime);
            }

            yield return gameEvent;
        }
    }
}
