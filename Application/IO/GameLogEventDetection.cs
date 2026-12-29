using SharedLibraryCore;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Interfaces;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Refit;
using Serilog.Context;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.IO
{
    public class GameLogEventDetection(
        ILogger<GameLogEventDetection> logger,
        IW4MServer server,
        Uri[] gameLogUris,
        IGameLogReaderFactory gameLogReaderFactory,
        TimeProvider timeProvider)
        : IDisposable
    {
        private long _previousFileSize;
        private readonly Server _server = server;

        private readonly IGameLogReader _reader =
            gameLogReaderFactory.CreateGameLogReader(gameLogUris, server.EventParser);

        private readonly bool _ignoreBots =
            server.Manager.GetApplicationSettings().Configuration()?.IgnoreBots ?? false;

        private readonly ILogger _logger = logger;
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;
        private string _lastError;
        private DateTimeOffset? _unreachableSince;
        private static readonly TimeSpan LogServerPatience = TimeSpan.FromSeconds(30);

        public async Task PollForChanges()
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                _cts.Token, _server.Manager.CancellationToken);

            if (_reader is IStreamedGameLogReader streamedReader)
            {
                await HandleStreamAsync(streamedReader, linkedCts.Token);
                return;
            }

            while (!linkedCts.Token.IsCancellationRequested)
            {
                if (_server.IsInitialized)
                {
                    try
                    {
                        await UpdateLogEvents();
                        _lastError = null;
                        _unreachableSince = null;
                    }

                    // a log server is back soon after a restart, so it is only worth mentioning if it is not
                    catch (ApiRequestException) when (
                        timeProvider.GetUtcNow() - (_unreachableSince ??= timeProvider.GetUtcNow()) < LogServerPatience)
                    {
                    }

                    catch (Exception e)
                    {
                        using (LogContext.PushProperty("Server", _server.ToString()))
                        {
                            // the same reason several times a second is only worth saying once
                            _logger.Log(e.Message == _lastError ? LogLevel.Debug : LogLevel.Error, e,
                                "Failed to update log event for {endpoint}", _server.EndPoint);
                        }

                        _lastError = e.Message;
                    }
                }

                try
                {
                    await Task.Delay(_reader.UpdateInterval, linkedCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _logger.LogDebug("Stopped polling for changes");
        }

        /// <summary>
        /// Handles events as they are sent, instead of asking for them
        /// </summary>
        private async Task HandleStreamAsync(IStreamedGameLogReader reader, CancellationToken token)
        {
            try
            {
                while (!_server.IsInitialized)
                {
                    await Task.Delay(100, token);
                }

                await foreach (var gameEvent in reader.StreamEventsAsync(token))
                {
                    try
                    {
                        HandleEvent(gameEvent);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Could not handle event line {Data} of {Endpoint}", gameEvent.Data,
                            _server.EndPoint);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _logger.LogDebug("Stopped waiting for events");
            }
            finally
            {
                (reader as IDisposable)?.Dispose();
            }
        }

        private async Task UpdateLogEvents()
        {
            var fileSize = _reader.Length;

            if (_previousFileSize == 0)
            {
                _previousFileSize = fileSize;
            }

            var fileDiff = fileSize - _previousFileSize;

            // this makes the http log get pulled
            if (fileDiff < 1 && fileSize != -1)
            {
                _previousFileSize = fileSize;
                return;
            }

            var events = await _reader.ReadEventsFromLog(fileDiff, _previousFileSize, _server);

            foreach (var gameEvent in events)
            {
                HandleEvent(gameEvent);
            }

            _previousFileSize = fileSize;
        }

        private void HandleEvent(GameEvent gameEvent)
        {
            try
            {
                gameEvent.Owner = _server;

                // we don't want to add the event if ignoreBots is on and the event comes from a bot
                if (!_ignoreBots || (_ignoreBots &&
                                     !((gameEvent.Origin?.IsBot ?? false) || (gameEvent.Target?.IsBot ?? false))))
                {
                    if ((gameEvent.RequiredEntity & GameEvent.EventRequiredEntity.Origin) ==
                        GameEvent.EventRequiredEntity.Origin && gameEvent.Origin.NetworkId != Utilities.WORLD_ID)
                    {
                        gameEvent.Origin = FindListed(gameEvent.Origin);
                    }

                    if ((gameEvent.RequiredEntity & GameEvent.EventRequiredEntity.Target) ==
                        GameEvent.EventRequiredEntity.Target)
                    {
                        gameEvent.Target = FindListed(gameEvent.Target);
                    }

                    if (gameEvent.Origin != null)
                    {
                        gameEvent.Origin.CurrentServer = _server;
                    }

                    if (gameEvent.Target != null)
                    {
                        gameEvent.Target.CurrentServer = _server;
                    }

                    _server.Manager.AddEvent(gameEvent);
                }
            }

            catch (InvalidOperationException)
            {
                if (_ignoreBots)
                {
                    return;
                }

                using (LogContext.PushProperty("Server", _server.ToString()))
                {
                    _logger.LogError("Could not find client in client list when parsing event line {data}",
                        gameEvent.Data);
                }
            }
        }

        /// <summary>
        /// Finds the client on the server that the log means. Bots go by a number made from their name. Logs that number
        /// them by slot also cut long names, so then the slot tells who it is. Only a number from a name fits in an int
        /// </summary>
        private EFClient FindListed(EFClient logged)
        {
            var clients = _server.GetClientsAsList();
            var isCutName = _server.EventParser.Configuration.HasSlotNumberedBots && logged.NetworkId is >= int.MinValue and <= int.MaxValue;
            return clients.FirstOrDefault(client => client.NetworkId == logged.NetworkId) ??
                   clients.First(client => isCutName && client.IsBot && client.ClientNumber == logged.ClientNumber);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _cts.Cancel();
            _cts.Dispose();
            _disposed = true;
        }
    }
}
