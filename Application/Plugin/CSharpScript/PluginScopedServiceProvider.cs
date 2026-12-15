using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IW4MAdmin.Application.Plugin.CSharpScript;

/// <summary>
/// A service provider that:
/// 1. First tries to instantiate services registered by the plugin (using root provider for their dependencies)
/// 2. Falls back to the root provider for all other services
/// </summary>
internal class PluginScopedServiceProvider : IServiceProvider, IDisposable
{
    private readonly Dictionary<Type, ServiceDescriptor> _pluginServiceDescriptors;
    private readonly Dictionary<Type, object> _resolvedServices = new();
    private readonly IServiceProvider _rootProvider;
    private readonly ILogger _logger;

    public PluginScopedServiceProvider(
        IServiceCollection pluginServices,
        IServiceProvider rootProvider,
        ILogger logger)
    {
        _rootProvider = rootProvider;
        _logger = logger;

        // Index the plugin's service descriptors by service type
        _pluginServiceDescriptors = pluginServices
            .ToDictionary(sd => sd.ServiceType, sd => sd);
    }

    public object? GetService(Type serviceType)
    {
        // Check if this is a plugin-registered service
        if (_pluginServiceDescriptors.TryGetValue(serviceType, out var descriptor))
        {
            return ResolvePluginService(serviceType, descriptor);
        }

        // Closed generics over plugin types (e.g. ILogger<TPlugin>) must not come from the root provider: it caches
        // them for the life of the process, which keeps the plugin's load context from unloading
        return TryResolvePluginTypedGeneric(serviceType, out var service)
            ? service
            :
            // Fall back to root provider
            _rootProvider.GetService(serviceType);
    }

    private bool TryResolvePluginTypedGeneric(Type serviceType, out object? service)
    {
        service = null;

        if (!serviceType.IsConstructedGenericType || !ReferencesCollectibleType(serviceType))
        {
            return false;
        }

        if (_resolvedServices.TryGetValue(serviceType, out service))
        {
            return true;
        }

        var descriptor = _rootProvider.GetService<RootServiceDescriptors>()
            ?.FindOpenGeneric(serviceType.GetGenericTypeDefinition());
        if (descriptor is null)
        {
            return false;
        }

        service = CreateInstance(descriptor.ImplementationType!.MakeGenericType(serviceType.GenericTypeArguments));

        if (descriptor.Lifetime != ServiceLifetime.Transient)
        {
            _resolvedServices[serviceType] = service;
        }

        return true;
    }

    /// <summary>
    /// Constructs with plain reflection rather than ActivatorUtilities, whose process-wide constructor cache treats
    /// Logger&lt;TPlugin&gt; as non-collectible (its Assembly is the generic definition's) and so pins the plugin.
    /// </summary>
    private object CreateInstance(Type implementationType)
    {
        foreach (var constructor in implementationType.GetConstructors()
                     .OrderByDescending(constructor => constructor.GetParameters().Length))
        {
            var parameters = constructor.GetParameters();
            var arguments = parameters.Select(parameter => GetService(parameter.ParameterType)).ToArray();

            if (arguments.All(argument => argument is not null))
            {
                return constructor.Invoke(arguments);
            }
        }

        throw new InvalidOperationException($"Unable to resolve the dependencies of {implementationType}");
    }

    private static bool ReferencesCollectibleType(Type type) =>
        type.Assembly.IsCollectible ||
        (type.IsConstructedGenericType && type.GenericTypeArguments.Any(ReferencesCollectibleType));

    private object? ResolvePluginService(Type serviceType, ServiceDescriptor descriptor)
    {
        // Check if already resolved (for singletons)
        if (descriptor.Lifetime == ServiceLifetime.Singleton &&
            _resolvedServices.TryGetValue(serviceType, out var existing))
        {
            return existing;
        }

        object? instance = null;

        try
        {
            if (descriptor.ImplementationInstance != null)
            {
                // Pre-created instance
                instance = descriptor.ImplementationInstance;
            }
            else if (descriptor.ImplementationFactory != null)
            {
                // Factory - pass this provider so it can resolve dependencies
                instance = descriptor.ImplementationFactory(this);
            }
            else if (descriptor.ImplementationType != null)
            {
                // Create instance using ActivatorUtilities - dependencies resolve through this provider, so
                // generics over plugin types (e.g. ILogger<TService>) stay in the plugin scope
                instance = ActivatorUtilities.CreateInstance(this, descriptor.ImplementationType);
            }

            // Cache singletons
            if (instance != null && descriptor.Lifetime == ServiceLifetime.Singleton)
            {
                _resolvedServices[serviceType] = instance;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve plugin service {ServiceType}", serviceType.Name);
        }

        return instance;
    }

    public void Dispose()
    {
        foreach (var service in _resolvedServices.Values)
        {
            if (service is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        _resolvedServices.Clear();
    }
}
