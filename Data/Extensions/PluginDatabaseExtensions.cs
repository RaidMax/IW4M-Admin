using Data.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Data.Extensions;

public static class PluginDatabaseExtensions
{
    /// <summary>
    /// Registers a SQLite database of a plugin, which is migrated before the plugin is loaded
    /// </summary>
    public static IServiceCollection AddPluginDatabase<TContext>(this IServiceCollection serviceCollection,
        string databasePath) where TContext : DbContext
    {
        var factory = new PluginDbContextFactory<TContext>($"Data Source={databasePath}");

        serviceCollection.AddSingleton<IDbContextFactory<TContext>>(factory);
        serviceCollection.AddSingleton(new PluginDatabaseRegistration(typeof(TContext).Name, databasePath,
            () => factory.CreateDbContext()));

        return serviceCollection;
    }
}
