#nullable enable
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Configuration;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// Knows how to talk to some servers in another way than over RCON. Register an implementation in
/// <c>RegisterDependencies</c> of a compiled plugin.
/// </summary>
public interface IGameServerConnectionProvider
{
    /// <summary>
    /// Asked each time a server is started, before anything else of it is known but its settings and parsers.
    /// </summary>
    /// <returns>the connection, or null if this server is none of the provider's</returns>
    Task<IGameServerConnection?> ConnectAsync(Server server, ServerConfiguration configuration, CancellationToken token);
}
