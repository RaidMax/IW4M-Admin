using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharedLibraryCore.Database;

namespace IW4MAdmin.Application.Migration;

public static class PluginDatabaseMigration
{
    /// <summary>
    /// brings the databases plugins registered up to date, before the plugins are loaded.
    /// one that fails is only unavailable to its own plugin
    /// </summary>
    public static async Task MigratePluginDatabases(IEnumerable<PluginDatabaseRegistration> registrations, ILogger logger,
        CancellationToken token)
    {
        foreach (var registration in registrations)
        {
            try
            {
                await using var context = registration.CreateContext();
                await context.Database.MigrateAsync(token);
                // reads can go on during writes. always SQLite, which remembers it
                await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", token);
                logger.LogInformation("Migrated plugin database {Context} at {Path}",
                    registration.ContextName, registration.DatabasePath);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Could not migrate plugin database {Context} at {Path}; this plugin's database will be unavailable",
                    registration.ContextName, registration.DatabasePath);
            }
        }
    }
}
