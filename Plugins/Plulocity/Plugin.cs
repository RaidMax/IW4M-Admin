using IW4MAdmin.Plugins.Plulocity.Components;
using IW4MAdmin.Plugins.Plulocity.Configuration;
using IW4MAdmin.Plugins.Plulocity.Services;
using Microsoft.Extensions.DependencyInjection;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using WebCommon.Services;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// Monitors the servers behind a Plulocity proxy through it, shows them as one, and moves players between them
/// </summary>
public class Plugin : IPluginV2
{
    public string Name => "Plulocity";
    public string Version => Utilities.GetVersionAsString();
    public string Author => "Amos";

    public Plugin(NetworkService networks, NetworkGroups groups, ManagedServers servers)
    {
        IManagementEventSubscriptions.Load += groups.OnLoad;
        IManagementEventSubscriptions.Unload += groups.OnUnload;
        IManagementEventSubscriptions.ClientStateDisposed += groups.OnClientLeft;
        IGameServerEventSubscriptions.MonitoringStarted += servers.OnMonitoringStarted;
        IGameServerEventSubscriptions.MonitoringStopped += networks.OnMonitoringStopped;
    }

    public static void RegisterDependencies(IServiceCollection serviceCollection)
    {
        serviceCollection.AddConfiguration("PlulocityPluginSettings", new PlulocityConfiguration());
        serviceCollection.AddSingleton<NetworkService>();
        serviceCollection.AddSingleton<ManagedServers>();
        serviceCollection.AddSingleton<NetworkGroups>();
        serviceCollection.AddSingleton<IGameServerConnectionProvider>(services => services.GetRequiredService<NetworkGroups>());
        serviceCollection.AddSingleton<IServerSource>(services => services.GetRequiredService<NetworkGroups>());
        serviceCollection.AddSingleton<IServerNetworkProvider>(services => services.GetRequiredService<NetworkGroups>());
        serviceCollection.AddSingleton<IRenderSlotProvider>(
            new SlotProvider(RenderSlots.ServerCardDetails.Name, typeof(NetworkServers)));
        serviceCollection.AddSingleton<IRenderSlotProvider>(
            new SlotProvider(RenderSlots.ScoreboardDetails.Name, typeof(ScoreboardServers)));
        serviceCollection.AddSingleton<IRenderSlotProvider>(
            new SlotProvider(RenderSlots.ServerPlayer.Name, typeof(PlayerServer)));
    }

    private sealed record SlotProvider(string SlotName, Type ComponentType, int Order = 0) : IRenderSlotProvider;
}
