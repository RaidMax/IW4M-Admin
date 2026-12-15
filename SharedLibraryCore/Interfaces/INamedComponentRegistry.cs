using System.Diagnostics.CodeAnalysis;

#nullable enable

namespace SharedLibraryCore.Interfaces;

/// <summary>
///     read-only view of the components currently loaded for the contract <typeparamref name="TComponent" />.
///     <para>
///     Components can be added, replaced or removed at any time as plugin files are hot reloaded, so
///     consumers should look components up when they need them and must not keep references to them
///     (for example in fields). A retained reference keeps the unloaded plugin's assembly in memory.
///     </para>
/// </summary>
/// <typeparam name="TComponent">the component contract</typeparam>
public interface INamedComponentRegistry<TComponent> where TComponent : class, INamedComponent
{
    /// <summary>
    ///     attempts to get the currently loaded component with the given name (case-insensitive).
    /// </summary>
    bool TryGet(string name, [NotNullWhen(true)] out TComponent? component);

    /// <summary>
    ///     a snapshot of all currently loaded components.
    /// </summary>
    IReadOnlyList<TComponent> GetAll();
}
