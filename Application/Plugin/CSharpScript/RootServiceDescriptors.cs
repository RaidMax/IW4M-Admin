using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;

namespace IW4MAdmin.Application.Plugin.CSharpScript;

/// <summary>
/// Gives plugin scopes access to the root's open generic registrations, so they can build closed generics over
/// plugin types themselves instead of having the root container cache them.
/// </summary>
public class RootServiceDescriptors(IServiceCollection rootServices)
{
    public ServiceDescriptor FindOpenGeneric(Type genericTypeDefinition) =>
        rootServices.LastOrDefault(descriptor => descriptor.ServiceType == genericTypeDefinition &&
                                                 descriptor is
                                                 {
                                                     IsKeyedService: false,
                                                     ImplementationType.IsGenericTypeDefinition: true
                                                 });
}
