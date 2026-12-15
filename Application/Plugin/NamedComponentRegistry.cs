using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using SharedLibraryCore.Interfaces;

#nullable enable

namespace IW4MAdmin.Application.Plugin;

/// <summary>
/// Host-side write access to a <see cref="NamedComponentRegistry{TComponent}" /> without knowing its
/// component type at compile time. Only the plugin host should use this; consumers get the read-only
/// <see cref="INamedComponentRegistry{TComponent}" />.
/// </summary>
public interface INamedComponentRegistryWriter
{
    /// <summary>
    /// The component contract this registry holds.
    /// </summary>
    Type ComponentType { get; }

    /// <summary>
    /// Adds a component on behalf of <paramref name="owner" /> (the plugin file it came from).
    /// Fails if another owner already registered a component with the same name.
    /// </summary>
    bool TryAdd(string owner, INamedComponent component, out string? existingOwner);

    /// <summary>
    /// Removes and returns every component registered by <paramref name="owner" />.
    /// </summary>
    IReadOnlyList<INamedComponent> RemoveOwner(string owner);
}

/// <summary>
/// Thread-safe registry of the components currently loaded for one contract. Registered as an open
/// generic singleton, so the host and every consumer share one instance per contract.
/// </summary>
public class NamedComponentRegistry<TComponent> : INamedComponentRegistry<TComponent>, INamedComponentRegistryWriter
    where TComponent : class, INamedComponent
{
    private readonly ConcurrentDictionary<string, Entry> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _writeLock = new();

    public Type ComponentType => typeof(TComponent);

    public bool TryGet(string name, [NotNullWhen(true)] out TComponent? component)
    {
        lock (_writeLock)
        {
            if (_components.TryGetValue(name, out var entry))
            {
                component = entry.Component;
                return true;
            }
        }

        component = null;
        return false;
    }

    public IReadOnlyList<TComponent> GetAll() => _components.Values.Select(entry => entry.Component).ToList();

    public bool TryAdd(string owner, INamedComponent component, out string? existingOwner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);

        if (component is not TComponent typedComponent)
        {
            throw new ArgumentException(
                $"Component {component.GetType().FullName} does not implement {typeof(TComponent).FullName}",
                nameof(component));
        }

        if (string.IsNullOrWhiteSpace(component.Name))
        {
            throw new ArgumentException($"Component {component.GetType().FullName} has no name", nameof(component));
        }

        lock (_writeLock)
        {
            if (_components.TryGetValue(component.Name, out var existing) &&
                !string.Equals(existing.Owner, owner, StringComparison.OrdinalIgnoreCase))
            {
                existingOwner = existing.Owner;
                return false;
            }

            _components[component.Name] = new Entry(owner, typedComponent);
            existingOwner = null;
            return true;
        }
    }

    public IReadOnlyList<INamedComponent> RemoveOwner(string owner)
    {
        lock (_writeLock)
        {
            var removed = new List<INamedComponent>();

            foreach (var (name, entry) in _components)
            {
                if (string.Equals(entry.Owner, owner, StringComparison.OrdinalIgnoreCase) &&
                    _components.TryRemove(name, out var removedEntry))
                {
                    removed.Add(removedEntry.Component);
                }
            }

            return removed;
        }
    }

    private sealed record Entry(string Owner, TComponent Component);
}
