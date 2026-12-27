using System.Collections.Generic;
using System.Threading;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// A game log that is sent to IW4MAdmin as it is written, so there is nothing to poll
/// </summary>
public interface IStreamedGameLogReader : IGameLogReader
{
    /// <summary>
    /// Every new event as soon as it is there. Goes on until cancelled, and gets over lost connections by itself
    /// </summary>
    IAsyncEnumerable<GameEvent> StreamEventsAsync(CancellationToken token);
}
