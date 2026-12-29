using System.Collections.Generic;
using System.Threading;

namespace SharedLibraryCore.Interfaces;

/// <summary>
///     represents the abstraction of game log reading
/// </summary>
public interface IGameLogReader
{
    /// <summary>
    ///     Every new event of the log, however the reader gets them. Goes on until cancelled, and gets over errors by itself
    /// </summary>
    /// <param name="server">server that the log is of</param>
    /// <param name="token">ends the reading</param>
    IAsyncEnumerable<GameEvent> ReadEventsAsync(Server server, CancellationToken token);
}
