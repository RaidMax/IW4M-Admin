using System;
using Microsoft.EntityFrameworkCore;

namespace SharedLibraryCore.Database;

/// <summary>
/// A plugin database that was registered with <c>AddDatabase</c>. It is migrated before plugins are loaded
/// </summary>
public sealed class PluginDatabaseRegistration
{
    public PluginDatabaseRegistration(string contextName, string databasePath,
        Func<DbContext> createContext)
    {
        ContextName = contextName;
        DatabasePath = databasePath;
        CreateContext = createContext;
    }

    /// <summary>The context type name (for diagnostics).</summary>
    public string ContextName { get; }

    /// <summary>Absolute path to the SQLite file backing this context.</summary>
    public string DatabasePath { get; }

    /// <summary>Constructs the plugin's context so the host can apply migrations and set up the database.</summary>
    public Func<DbContext> CreateContext { get; }
}
