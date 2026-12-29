using SharedLibraryCore;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Interfaces;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Serilog.Context;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.IO
{
    public class GameLogEventDetection(
        ILogger<GameLogEventDetection> logger,
        IW4MServer server,
        Uri[] gameLogUris,
        IGameLogReaderFactory gameLogReaderFactory)
        : IDisposable
    {
        private readonly Server _server = server;

        private readonly IGameLogReader _reader =
            gameLogReaderFactory.CreateGameLogReader(gameLogUris, server.EventParser);

        private readonly bool _ignoreBots =
            server.Manager.GetApplicationSettings().Configuration()?.IgnoreBots ?? false;

        private readonly ILogger _logger = logger;
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;

        /// <summary>
        /// Handles what the game logs until the server is no longer monitored
        /// </summary>
        public async Task HandleLogAsync()
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                _cts.Token, _server.Manager.CancellationToken);
            var token = linkedCts.Token;

            try
            {
                while (!_server.IsInitialized)
                {
                    await Task.Delay(100, token);
                }

                await foreach (var gameEvent in _reader.ReadEventsAsync(_server, token))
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
                _logger.LogDebug("Stopped reading the game log");
            }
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
