using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Configuration;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// Knows of servers to monitor that are not in IW4MAdmin's own settings. Asked once, at the start. Later ones are up to
/// the plugin, with <see cref="IManager.AddServerAsync"/> and <see cref="IManager.RemoveServerAsync"/>.
/// </summary>
public interface IServerSource
{
    /// <summary>If it is set up to have any. IW4MAdmin does not ask for a first server then</summary>
    bool HasServers { get; }

    /// <summary>
    /// The servers to start with, without those in IW4MAdmin's settings. There is a task for each place that has to be
    /// asked. One that fails counts as a server that cannot be reached.
    /// </summary>
    IEnumerable<Task<IReadOnlyList<ServerConfiguration>>> GetServersAsync(IManager manager, CancellationToken token);
}
