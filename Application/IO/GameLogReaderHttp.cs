using IW4MAdmin.Application.API.GameLogServer;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Refit;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.IO
{
    /// <summary>
    /// provides capability of reading log files over HTTP
    /// </summary>
    class GameLogReaderHttp : PollingGameLogReader
    {
        private readonly IEventParser _eventParser;
        private readonly IGameLogServer _logServerApi;
        private readonly ILogger _logger;
        private readonly string _safeLogPath;
        private readonly TimeProvider _timeProvider;
        private string lastKey = "next";
        private DateTimeOffset? _unreachableSince;

        /// <summary>A log server is back soon after a restart, so that is only worth mentioning if it is not</summary>
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        public GameLogReaderHttp(Uri[] gameLogServerUris, IEventParser parser, ILogger<GameLogReaderHttp> logger,
            TimeProvider timeProvider) : base(logger)
        {
            _eventParser = parser;
            _logServerApi = RestService.For<IGameLogServer>(gameLogServerUris[0].ToString());
            _safeLogPath = gameLogServerUris[1].LocalPath.ToBase64UrlSafeString();
            _logger = logger;
            _timeProvider = timeProvider;
        }

        protected override TimeSpan UpdateInterval => TimeSpan.FromMilliseconds(500);

        protected override async Task<IEnumerable<GameEvent>> ReadNewEventsAsync(Server server)
        {
            var events = new List<GameEvent>();
            LogInfo response;

            try
            {
                response = await _logServerApi.Log(_safeLogPath, lastKey);
                _unreachableSince = null;
            }
            catch (ApiRequestException ex) when (
                _timeProvider.GetUtcNow() - (_unreachableSince ??= _timeProvider.GetUtcNow()) < Patience)
            {
                _logger.LogDebug(ex, "Cannot reach the log server of {LogPath}", _safeLogPath);
                return events;
            }

            lastKey = response.NextKey;

            if (!response.Success && string.IsNullOrEmpty(lastKey))
            {
                _logger.LogError("Could not get log server info of {logPath}", _safeLogPath);
                return events;
            }

            else if (!string.IsNullOrWhiteSpace(response.Data))
            {
                // parse each line
                var lines = response.Data
                     .Split('\n')
                     .Where(_line => _line.Length > 0);

                foreach (string eventLine in lines)
                {
                    try
                    {
                        // this trim end should hopefully fix the nasty runaway regex
                        var gameEvent = _eventParser.GenerateGameEvent(eventLine.TrimEnd('\r'));
                        events.Add(gameEvent);
                    }

                    catch (Exception e)
                    {
                        _logger.LogError(e, "Could not properly parse event line from http {eventLine}", eventLine);
                    }
                }
            }

            return events;
        }
    }
}
