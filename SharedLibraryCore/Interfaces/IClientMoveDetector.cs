using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Helpers;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// Knows when a player who joins a server was moved there from another one, rather than having come by themself.
/// Register an implementation in <c>RegisterDependencies</c>. All of them are asked before anyone hears of the join.
/// </summary>
public interface IClientMoveDetector
{
    /// <param name="client">player who joins, with the server they join</param>
    /// <param name="token">cancelled when the join cannot wait any longer</param>
    /// <returns>the move, or null if this is a visit of its own</returns>
    Task<ClientMove> DetectMoveAsync(EFClient client, CancellationToken token);
}
