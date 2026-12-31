using System.Threading;
using System.Threading.Tasks;
using Data.Models;

namespace SharedLibraryCore.Interfaces;

/// <summary>
///     describes the capabilities of the map repository
/// </summary>
public interface IMapRepository
{
    /// <summary>
    ///     retrieves the database id of a map, and adds the map if it has not been played before
    /// </summary>
    /// <param name="name">name of the map in the game (e.g. mp_rust)</param>
    /// <param name="game">game the map belongs to</param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<int> GetOrCreateMapId(string name, Reference.Game game, CancellationToken token = default);
}
