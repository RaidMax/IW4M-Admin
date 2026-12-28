using System.Collections.Concurrent;
using System.Net;
using IW4MAdmin.Plugins.Plulocity.Configuration;
using IW4MAdmin.Plugins.Plulocity.Models;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity.Services;

/// <summary>
/// Has the servers of networks monitored for as long as they are in the network, unless IW4MAdmin's own settings have
/// them too. Those are left to the settings, and only controlled through the network.
/// </summary>
public class ManagedServers(ILogger<ManagedServers> logger, ApplicationConfiguration appConfig, TimeProvider timeProvider)
{
    // taking a server out ends everyone's game for the statistics, so one answer without it is not enough
    private const int MissesAllowed = 1;

    /// <summary>The usual parser of a game, by the proxy's name for the game</summary>
    private static readonly Dictionary<string, string> Parsers = new()
    {
        ["t4mp"] = "Plutonium T4 MP Parser",
        ["t4sp"] = "Plutonium T4 CO-OP/Zombies Parser",
        ["t5mp"] = "Plutonium T5 Parser (2025)",
        ["t5sp"] = "Plutonium T5 Parser (2025)",
        ["t6mp"] = "Plutonium T6 Parser (2024)",
        ["t6zm"] = "Plutonium T6 Parser (2024)",
        ["iw5mp"] = "Plutonium IW5 Parser",
        ["cod1"] = "Call of Duty Parser",
        ["coduo"] = "Call of Duty: United Offensive Parser",
        ["cod2"] = "Call of Duty 2 Parser",
        ["cod2x"] = "Call of Duty 2 Parser",
        ["cod4x"] = "CoD4x Parser",
        ["iw4x"] = "IW4x Parser",
        ["boiii"] = "BOIII Parser"
    };

    // one that does not answer is tried again, but less and less often
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private const int MostDoublings = 6;

    private sealed record Managed(string NetworkId, string Name, ServerConfiguration Configuration, DateTimeOffset AddedAt)
    {
        public int Misses { get; set; }
        public DateTimeOffset AddedAt { get; set; } = AddedAt;
        public int Retries { get; set; }
        public TimeSpan NextRetry => RetryDelay * Math.Pow(2, Math.Min(Retries, MostDoublings));
    }

    private readonly ConcurrentDictionary<string, Managed> _managed = new();

    /// <summary>Servers that belong to another network already, by the names of both networks</summary>
    public event Action<IManager, string, string, string>? HasSameAddress;

    /// <summary>The network that a server at this address was added for, or null if it was not</summary>
    public string? NetworkOf(ServerConfiguration server) => _managed.GetValueOrDefault(KeyOf(server))?.NetworkId;

    private static string KeyOf(ServerConfiguration server) => $"{server.IPAddress}:{server.Port}";

    /// <summary>The servers to monitor from the start, whether they are up or not</summary>
    public async Task<IReadOnlyList<ServerConfiguration>> StartWithAsync(IManager manager, string networkId,
        NetworkConfiguration settings, GameNetwork network, IPEndPoint proxy)
    {
        var servers = new List<ServerConfiguration>();

        foreach (var item in network.Servers)
        {
            // those that are down are left until they are up, or one of them would keep IW4MAdmin from starting
            if (IsUp(item) && Configure(manager, settings, network, item, proxy) is { } server && !await IsInSettingsAsync(server) &&
                Claim(manager, networkId, network, item, server))
            {
                servers.Add(server);
            }
        }

        return servers;
    }

    private static bool IsUp(GameNetworkServer server) => server is { IsOnline: true, IsUnmanaged: false };

    private bool Claim(IManager manager, string networkId, GameNetwork network, GameNetworkServer item, ServerConfiguration server)
    {
        var key = KeyOf(server);

        if (_managed.TryAdd(key, new Managed(networkId, item.Name, server, timeProvider.GetUtcNow())))
        {
            return true;
        }

        if (IsTaken(networkId, key))
        {
            HasSameAddress?.Invoke(manager, network.Name, item.Name, key);
        }

        return false;
    }

    // Two proxies can have the same internal address for a server. Those are not one, and must not be mixed up.
    private bool IsTaken(string networkId, string key) => _managed.TryGetValue(key, out var other) && other.NetworkId != networkId;

    /// <summary>
    /// Adds and removes servers after what the network and the settings say now
    /// </summary>
    /// <returns>names of the servers that are or will be monitored because of this</returns>
    public async Task<IReadOnlySet<string>> UpdateAsync(IManager manager, string networkId, NetworkConfiguration settings,
        GameNetwork network, IPEndPoint proxy, IReadOnlyCollection<string> monitored, CancellationToken token)
    {
        var handled = new HashSet<string>();
        var wanted = new Dictionary<string, (string Name, ServerConfiguration Server)>();

        foreach (var item in network.Servers)
        {
            if (Configure(manager, settings, network, item, proxy) is not { } server)
            {
                continue;
            }

            handled.Add(item.Name);
            var key = KeyOf(server);

            if (IsTaken(networkId, key))
            {
                HasSameAddress?.Invoke(manager, network.Name, item.Name, key);
                continue;
            }

            // a new one that is down is left until it is up. This one is monitored already, or will be
            if (_managed.ContainsKey(key) || IsUp(item) && !monitored.Contains(item.Name) && !await IsInSettingsAsync(server))
            {
                wanted.TryAdd(key, (item.Name, server));
            }
        }

        foreach (var (key, managed) in _managed.Where(item => item.Value.NetworkId == networkId))
        {
            if (!wanted.TryGetValue(key, out var now))
            {
                if (managed.Misses++ >= MissesAllowed)
                {
                    await RemoveAsync(manager, key, "it is no longer in the network", token);
                }

                continue;
            }

            managed.Misses = 0;

            // it is followed by its name
            if (managed.Name != now.Name)
            {
                await RemoveAsync(manager, key, $"it is called {now.Name} now", token);
                continue;
            }

            if (NeedsRestart(managed.Configuration, now.Server))
            {
                await RemoveAsync(manager, key, "its settings changed", token);
                continue;
            }

            managed.Configuration.Rules = now.Server.Rules;
            managed.Configuration.CustomHostname = now.Server.CustomHostname;
            managed.Configuration.ReservedSlotNumber = now.Server.ReservedSlotNumber;
        }

        foreach (var (key, (name, server)) in wanted)
        {
            if (_managed.TryGetValue(key, out var managed) && !monitored.Contains(name) &&
                timeProvider.GetUtcNow() - managed.AddedAt > managed.NextRetry && network.Servers.Any(item => item.Name == name && IsUp(item)))
            {
                managed.AddedAt = timeProvider.GetUtcNow();
                managed.Retries++;
                _ = Task.Run(() => AddAsync(manager, key, managed.Configuration, token), CancellationToken.None);
            }

            if (_managed.TryAdd(key, new Managed(networkId, name, server, timeProvider.GetUtcNow())))
            {
                logger.LogInformation("Adding {Server} at {Address}, as it is in the network {Network}", name, key, network.Name);
                _ = Task.Run(() => AddAsync(manager, key, server, token), CancellationToken.None);
            }
        }

        return handled;
    }

    /// <summary>Lets go of the servers of all other networks</summary>
    public async Task KeepOnlyAsync(IManager manager, IReadOnlyCollection<string> networkIds, CancellationToken token)
    {
        foreach (var key in _managed.Where(item => !networkIds.Contains(item.Value.NetworkId)).Select(item => item.Key))
        {
            await RemoveAsync(manager, key, "the network is no longer in the settings", token);
        }
    }

    private async Task AddAsync(IManager manager, string key, ServerConfiguration server, CancellationToken token)
    {
        try
        {
            await manager.AddServerAsync(server, false, token);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not add the server at {Address} yet", key);
            }
        }
    }

    private async Task RemoveAsync(IManager manager, string key, string reason, CancellationToken token)
    {
        if (!_managed.TryRemove(key, out var managed))
        {
            return;
        }

        // it was added there in the meantime, so it is up to them now
        if (appConfig.Servers?.Any(server => KeyOf(server) == key) ?? false)
        {
            return;
        }

        logger.LogInformation("Removing {Server} at {Address}, as {Reason}", managed.Name, key, reason);
        await manager.RemoveServerAsync(key, false, token);
    }

    /// <summary>
    /// Players cannot use the address that a server of a network is monitored at, so that must not be shown until the
    /// network's is known
    /// </summary>
    public Task OnMonitoringStarted(MonitorStartEvent startEvent, CancellationToken token)
    {
        if (startEvent.Server is Server { Connection: Link.LinkConnection } server)
        {
            server.JoinAddress ??= new ServerJoinAddress(null, null);
        }

        return Task.CompletedTask;
    }

    /// <summary>What IW4MAdmin needs to monitor a server, or null if that is not known or not wanted</summary>
    public static ServerConfiguration? Configure(IManager manager, NetworkConfiguration settings, GameNetwork network,
        GameNetworkServer server, IPEndPoint proxy)
    {
        var details = settings.Servers?.GetValueOrDefault(server.Name) ?? new NetworkServerConfiguration();
        var address = string.IsNullOrEmpty(details.Address)
            ? KnownNetwork.GameEndPoint(server.GameAddress, proxy.Address)?.ToString()
            : details.Address;

        if (address?.Split(':') is not [var host, var port] || !ushort.TryParse(port, out var number))
        {
            return null;
        }

        var parserName = string.IsNullOrEmpty(settings.Parser) ? Parsers.GetValueOrDefault(network.Game) : settings.Parser;
        var parser = manager.AdditionalRConParsers.FirstOrDefault(parser =>
                         parserName is not null && (parser.Name == parserName || parser.Version == parserName)) ??
                     throw new InvalidOperationException($"There is no parser \"{parserName}\" for the game " +
                         $"\"{network.Game}\". Set Parser in the settings of the network");

        return new ServerConfiguration
        {
            IPAddress = host,
            Port = number,
            RConParserVersion = parser.Name,
            EventParserVersion = parser.Name,
            CustomHostname = string.IsNullOrEmpty(details.CustomHostname) ? null : details.CustomHostname,
            PerformanceBucketCode = details.PerformanceBucketCode,
            Rules = details.Rules ?? [],
            AutoMessages = details.AutoMessages ?? [],
            ReservedSlotNumber = details.ReservedSlotNumber
        };
    }

    private static bool NeedsRestart(ServerConfiguration before, ServerConfiguration now) =>
        before.RConParserVersion != now.RConParserVersion ||
        before.PerformanceBucketCode != now.PerformanceBucketCode ||
        !before.AutoMessages.SequenceEqual(now.AutoMessages);

    /// <summary>If IW4MAdmin's own settings have this server, also by another name for the same address</summary>
    private async Task<bool> IsInSettingsAsync(ServerConfiguration server)
    {
        IPAddress[]? addresses = null;

        foreach (var other in (appConfig.Servers ?? []).Where(other => other.Port == server.Port))
        {
            if (string.Equals(other.IPAddress, server.IPAddress, StringComparison.OrdinalIgnoreCase) ||
                (addresses ??= await ResolveAsync(server.IPAddress)).Intersect(await ResolveAsync(other.IPAddress)).Any())
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<IPAddress[]> ResolveAsync(string host)
    {
        try
        {
            return await Dns.GetHostAddressesAsync(host);
        }
        catch (Exception)
        {
            return [];
        }
    }
}
