using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Serilog.Context;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.IO;

/// <summary>
/// Reads logs that have to be asked for news again and again
/// </summary>
internal abstract class PollingGameLogReader(ILogger logger) : IGameLogReader
{
    private string _lastError;

    /// <summary>How often to ask</summary>
    protected abstract TimeSpan UpdateInterval { get; }

    /// <summary>The events since the last time</summary>
    protected abstract Task<IEnumerable<GameEvent>> ReadNewEventsAsync(Server server);

    public async IAsyncEnumerable<GameEvent> ReadEventsAsync(Server server, [EnumeratorCancellation] CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            foreach (var gameEvent in await TryReadAsync(server))
            {
                yield return gameEvent;
            }

            await Task.Delay(UpdateInterval, token);
        }
    }

    private async Task<IEnumerable<GameEvent>> TryReadAsync(Server server)
    {
        try
        {
            var events = await ReadNewEventsAsync(server);
            _lastError = null;
            return events;
        }
        catch (Exception ex)
        {
            using (LogContext.PushProperty("Server", server.ToString()))
            {
                // the same reason several times a second is only worth saying once
                logger.Log(ex.Message == _lastError ? LogLevel.Debug : LogLevel.Error, ex,
                    "Failed to update log event for {Endpoint}", server.EndPoint);
            }

            _lastError = ex.Message;
            return [];
        }
    }
}
