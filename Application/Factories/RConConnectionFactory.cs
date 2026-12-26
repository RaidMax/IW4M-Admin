using System;
using System.Net;
using SharedLibraryCore.Interfaces;
using System.Text;
using Integrations.Cod;
using Integrations.Source;
using Integrations.Source.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedLibraryCore.Configuration;

namespace IW4MAdmin.Application.Factories
{
    /// <summary>
    /// implementation of IRConConnectionFactory
    /// </summary>
    internal class RConConnectionFactory : IRConConnectionFactory
    {
        // from the provider itself, as plugins can connect before it is registered
        private static readonly Encoding GameEncoding =
            CodePagesEncodingProvider.Instance.GetEncoding("windows-1252");

        private readonly IServiceProvider _serviceProvider;

        /// <summary>
        /// Base constructor
        /// </summary>
        /// <param name="logger"></param>
        public RConConnectionFactory(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        /// <inheritdoc/>
        public IRConConnection CreateConnection(IPEndPoint ipEndpoint, string password, string rconEngine)
        {
            return rconEngine switch
            {
                "COD" => new CodRConConnection(ipEndpoint, password,
                    _serviceProvider.GetRequiredService<ILogger<CodRConConnection>>(), GameEncoding,
                    _serviceProvider.GetRequiredService<ApplicationConfiguration>()?.ServerConnectionAttempts ?? 6),
                "Source" => new SourceRConConnection(
                    _serviceProvider.GetRequiredService<ILogger<SourceRConConnection>>(),
                    _serviceProvider.GetRequiredService<IRConClientFactory>(), ipEndpoint, password),
                _ => throw new ArgumentException($"No supported RCon engine available for '{rconEngine}'")
            };
        }
    }
}