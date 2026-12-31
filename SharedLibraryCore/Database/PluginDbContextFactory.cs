using System;
using Microsoft.EntityFrameworkCore;

namespace SharedLibraryCore.Database;

/// <summary>
/// Creates contexts for a database of a plugin, which is always SQLite. Not registered with
/// <c>AddDbContextFactory</c>, because its options would replace the ones of IW4MAdmin's own database
/// </summary>
public sealed class PluginDbContextFactory<TContext> : IDbContextFactory<TContext>
    where TContext : DbContext
{
    private readonly DbContextOptions<TContext> _options;

    public PluginDbContextFactory(string connectionString)
    {
        _options = new DbContextOptionsBuilder<TContext>()
            .UseSqlite(connectionString)
            .Options;
    }

    public TContext CreateDbContext() =>
        (TContext)(Activator.CreateInstance(typeof(TContext), _options)
                   ?? throw new InvalidOperationException(
                       $"Could not construct {typeof(TContext).Name}; it must have a public " +
                       $"constructor taking DbContextOptions<{typeof(TContext).Name}>."));
}
