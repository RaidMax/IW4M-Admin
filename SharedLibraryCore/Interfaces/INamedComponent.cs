namespace SharedLibraryCore.Interfaces;

/// <summary>
///     a named, swappable implementation of a contract that the host discovers in plugin files and
///     holds in an <see cref="INamedComponentRegistry{TComponent}" />.
///     <para>
///     Component contracts are interfaces deriving from this one and must be declared in a shared
///     (non-plugin) assembly such as SharedLibraryCore, so the host and every plugin agree on the type.
///     The host registers an implementation under each such contract it implements, and removes it again
///     (disposing it if it is <see cref="System.IDisposable" />) when its plugin file is unloaded or reloaded.
///     </para>
/// </summary>
public interface INamedComponent
{
    /// <summary>
    ///     unique (case-insensitive) name of the component within its contract, used as the registry key
    ///     and referenced by configuration.
    /// </summary>
    string Name { get; }
}
