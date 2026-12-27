using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// Has the servers of networks monitored that are not in IW4MAdmin's own settings, for as long as they are in the
/// network. Those that are in the settings are left to them.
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

    private static string KeyOf(ServerConfiguration server) => $"{server.IPAddress}:{server.Port}";

    /// <summary>The servers to monitor from the start, whether they are up or not</summary>
    public async Task<IReadOnlyList<ServerConfiguration>> StartWithAsync(IManager manager, string networkId,
        NetworkConfiguration settings, GameNetwork network, IPEndPoint proxy)
    {
        var servers = new List<ServerConfiguration>();

        foreach (var item in network.Servers)
        {
            if (Configure(manager, settings, network, item, proxy) is { } server && !await IsInSettingsAsync(server) &&
                _managed.TryAdd(KeyOf(server), new Managed(networkId, item.Name, server, timeProvider.GetUtcNow())))
            {
                servers.Add(server);
            }
        }

        return servers;
    }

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

            // a new one that is down is left until it is up. This one is monitored already, or will be
            if (_managed.ContainsKey(key) || item.IsOnline && !monitored.Contains(item.Name) && !await IsInSettingsAsync(server))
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
                timeProvider.GetUtcNow() - managed.AddedAt > managed.NextRetry && network.Servers.Any(item => item.Name == name && item.IsOnline))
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
    /// Has a server of a network write its log, which IW4MAdmin only sees to if the path of the log is not set. And
    /// players cannot use the address it is monitored at, so that must not be shown until the network's is known.
    /// </summary>
    public async Task OnMonitoringStarted(MonitorStartEvent startEvent, CancellationToken token)
    {
        if (startEvent.Server is not Server server || !_managed.ContainsKey(server.Id))
        {
            return;
        }

        server.JoinAddress ??= new ServerJoinAddress(null, null);

        if (!server.RconParser.CanGenerateLogPath || string.IsNullOrEmpty(server.ServerConfig.ManualLogPath))
        {
            return;
        }

        try
        {
            if ((await server.GetMappedDvarValueOrDefaultAsync<int>("g_logsync", token: token)).Value == 0)
            {
                await server.SetDvarAsync("g_logsync", 2, token);
            }

            if (string.IsNullOrWhiteSpace((await server.GetMappedDvarValueOrDefaultAsync<string>("g_log", token: token)).Value))
            {
                await server.SetDvarAsync("g_log", "games_mp.log", token);
            }

            await server.SetDvarAsync("logfile", 2, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not make sure that {Server} writes its log", server.Id);
        }
    }

    /// <summary>What IW4MAdmin needs to monitor a server, or null if that is not known or not wanted</summary>
    private ServerConfiguration? Configure(IManager manager, NetworkConfiguration settings, GameNetwork network,
        GameNetworkServer server, IPEndPoint proxy)
    {
        var details = settings.Servers?.GetValueOrDefault(server.Name) ?? new NetworkServerConfiguration();
        var password = string.IsNullOrEmpty(details.Password) ? settings.ServerPassword : details.Password;
        var address = string.IsNullOrEmpty(details.Address)
            ? KnownNetwork.GameEndPoint(server.GameAddress, proxy.Address)?.ToString()
            : details.Address;

        if (string.IsNullOrEmpty(password) || address?.Split(':') is not [var host, var port] ||
            !ushort.TryParse(port, out var number))
        {
            return null;
        }

        var parserName = string.IsNullOrEmpty(settings.Parser) ? Parsers.GetValueOrDefault(network.Game) : settings.Parser;
        var parser = manager.AdditionalRConParsers.FirstOrDefault(parser =>
                         parserName is not null && (parser.Name == parserName || parser.Version == parserName)) ??
                     throw new InvalidOperationException($"There is no parser \"{parserName}\" for the game " +
                         $"\"{network.Game}\". Set Parser in the settings of the network");

        var hasOwnLog = !string.IsNullOrEmpty(details.ManualLogPath) || details.GameLogServerUrl is not null;
        var logFromProxy = !hasOwnLog && network.HasLogs;

        return new ServerConfiguration
        {
            IPAddress = host,
            Port = number,
            Password = password,
            RConParserVersion = parser.Name,
            EventParserVersion = parser.Name,
            CustomHostname = string.IsNullOrEmpty(details.CustomHostname) ? null : details.CustomHostname,
            PerformanceBucketCode = details.PerformanceBucketCode,
            Rules = details.Rules ?? [],
            AutoMessages = details.AutoMessages ?? [],
            ReservedSlotNumber = details.ReservedSlotNumber,
            ManualLogPath = logFromProxy ? $"file:///{Uri.EscapeDataString(server.Name)}" : details.ManualLogPath,
            GameLogServerUrl = logFromProxy
                ? new Uri($"http://:{Uri.EscapeDataString(settings.Password)}@{proxy}/")
                : details.GameLogServerUrl
        };
    }

    private static bool NeedsRestart(ServerConfiguration before, ServerConfiguration now) =>
        before.Password != now.Password || before.RConParserVersion != now.RConParserVersion ||
        before.PerformanceBucketCode != now.PerformanceBucketCode || before.ManualLogPath != now.ManualLogPath ||
        before.GameLogServerUrl?.OriginalString != now.GameLogServerUrl?.OriginalString ||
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
