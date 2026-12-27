using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Configuration;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// Knows of servers to monitor that are not in IW4MAdmin's own settings. Register an implementation in
/// <c>RegisterDependencies</c> of a compiled plugin.
/// <para>
/// It is asked once, at the start. Servers that come or go later are up to the plugin, with
/// <see cref="IManager.AddManagedServerAsync"/> and <see cref="IManager.RemoveServerAsync"/>.
/// </para>
/// </summary>
public interface IServerSource
{
    /// <summary>Name of the plugin, which its servers get as <see cref="Server.ManagedBy"/></summary>
    string Name { get; }

    /// <summary>If it is set up to have any. IW4MAdmin does not ask for a first server then</summary>
    bool HasServers { get; }

    /// <summary>
    /// The servers to start with, without those that are in IW4MAdmin's settings already. There is a task for each
    /// place that has to be asked. One that fails counts as a server that cannot be reached: IW4MAdmin only starts
    /// without it if it is allowed to start without servers.
    /// </summary>
    IEnumerable<Task<IReadOnlyList<ServerConfiguration>>> GetServersAsync(IManager manager, CancellationToken token);
}
