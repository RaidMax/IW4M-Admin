using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Models;
using Data.Models.Client.Stats.Reference;
using Microsoft.EntityFrameworkCore;
using SharedLibraryCore.Interfaces;

namespace SharedLibraryCore.Repositories;

/// <inheritdoc/>
public class MapRepository(IDatabaseContextFactory contextFactory) : IMapRepository
{
    // servers can start the same new map at the same time
    private readonly SemaphoreSlim _onCreate = new(1, 1);

    /// <inheritdoc/>
    public async Task<int> GetOrCreateMapId(string name, Reference.Game game, CancellationToken token = default)
    {
        await _onCreate.WaitAsync(token);

        try
        {
            await using var context = contextFactory.CreateContext();
            var map = await context.Maps.FirstOrDefaultAsync(map => map.Name == name && map.Game == game, token);

            if (map is null)
            {
                map = new EFMap { Name = name, Game = game };
                context.Maps.Add(map);
                await context.SaveChangesAsync(token);
            }

            return map.MapId;
        }
        finally
        {
            _onCreate.Release();
        }
    }
}
