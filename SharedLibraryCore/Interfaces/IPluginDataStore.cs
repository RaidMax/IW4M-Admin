namespace SharedLibraryCore.Interfaces;

/// <summary>
/// A plugin's own directory for its files, <c>Plugins/&lt;plugin&gt;/</c>. It is created when it is first used
/// </summary>
/// <typeparam name="TPlugin">any type of the plugin</typeparam>
public interface IPluginDataStore<TPlugin>
{
    /// <summary>
    /// Absolute path to the plugin's data folder. Created on first access.
    /// </summary>
    string RootPath { get; }

    /// <summary>
    /// Resolves a path inside the plugin folder, creating any intermediate directories along the way
    /// (e.g. <c>GetPath("playerdata", "42", "stats.json")</c>). Throws if the resulting path would
    /// escape the plugin folder.
    /// </summary>
    string GetPath(params string[] segments);

    /// <summary>
    /// Copies a resource embedded in the plugin assembly out into the plugin folder on first run
    /// (handy for seeding a default file). No-op when the target already exists unless
    /// <paramref name="overwrite"/> is set. Nested resource paths are supported. Returns the written
    /// path.
    /// </summary>
    Task<string> EnsureAsset(string embeddedResourceName, bool overwrite = false);
}
