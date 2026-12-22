using IW4MAdmin.Application.IO;
using Microsoft.Extensions.DependencyInjection;
using SharedLibraryCore.Interfaces;
using System;
using Microsoft.Extensions.Logging;

namespace IW4MAdmin.Application.Factories
{
    public class GameLogReaderFactory : IGameLogReaderFactory
    {
        private readonly IServiceProvider _serviceProvider;

        public GameLogReaderFactory(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public IGameLogReader CreateGameLogReader(Uri[] logUris, IEventParser eventParser)
        {
            var reader = CreateReader(logUris, eventParser);
            var mappings = eventParser.Configuration.MapChange.GroupMapping;
            return mappings.ContainsKey(ParserRegex.GroupType.RConStatusMap) &&
                   mappings.ContainsKey(ParserRegex.GroupType.RConStatusGametype)
                ? new MatchHeaderReader(reader)
                : reader;
        }

        private IGameLogReader CreateReader(Uri[] logUris, IEventParser eventParser)
        {
            var baseUri = logUris[0];
            if (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps)
            {
                return new GameLogReaderHttp(logUris, eventParser,
                    _serviceProvider.GetRequiredService<ILogger<GameLogReaderHttp>>());
            }

            if (baseUri.Scheme == Uri.UriSchemeFile)
            {
                return new GameLogReader(baseUri.LocalPath, eventParser,
                    _serviceProvider.GetRequiredService<ILogger<GameLogReader>>());
            }

            if (baseUri.Scheme == Uri.UriSchemeNetTcp)
            {
                return new NetworkGameLogReader(logUris, eventParser,
                    _serviceProvider.GetRequiredService<ILogger<NetworkGameLogReader>>());
            }

            throw new NotImplementedException($"No log reader implemented for Uri scheme \"{baseUri.Scheme}\"");
        }
    }
}
