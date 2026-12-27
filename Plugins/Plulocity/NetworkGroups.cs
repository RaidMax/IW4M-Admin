using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Data.Models;
using IW4MAdmin.Plugins.Plulocity.Components;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// The networks of the plugin's own settings, whose real servers are monitored. All statistics come from those. The
/// network itself is never a server to IW4MAdmin, so that nothing can count it, and only says what belongs together.
/// Also tells the rest of IW4MAdmin of all networks, these and those that are monitored as one server.
/// </summary>
public class NetworkGroups(ILogger<NetworkGroups> logger, PlulocityConfiguration configuration,
    IRConConnectionFactory connectionFactory, NetworkService networks, ApplicationConfiguration appConfig,
    ManagedServers servers, TimeProvider timeProvider) : IServerNetworkProvider, IServerSource
{
    private static readonly TimeSpan MoveMemory = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan QuickMove = TimeSpan.FromSeconds(10);

    /// <summary>How long a server may take to be monitored before anyone is told that it is not</summary>
    public TimeSpan WarningDelay { get; set; } = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(string Address, string Password, string Parser), IRConConnection> _connections = new();
    private readonly ConcurrentDictionary<(long NetworkId, Reference.Game Game), (EFClient Client, DateTimeOffset At)> _left = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _groupedSince = new();
    private readonly ConcurrentDictionary<(string NetworkId, string Server), DateTimeOffset> _missingSince = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();
    private CancellationTokenSource? _running;
    private bool _isStarted;

    public static string IdOf(NetworkConfiguration network) => $"network:{network.Address}";

    public Task OnLoad(IManager manager, CancellationToken token)
    {
        logger.LogInformation("{Count} networks are set up in the plugin's own settings, to group their servers",
            configuration.Networks?.Length ?? 0);
        _running = CancellationTokenSource.CreateLinkedTokenSource(manager.CancellationToken);

        _ = Task.Run(() => KeepAskingAsync(manager, _running.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task OnUnload(IManager manager, CancellationToken token)
    {
        _running?.Cancel();
        return Task.CompletedTask;
    }

    private async Task KeepAskingAsync(IManager manager, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await UpdateAllAsync(manager, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not update the networks");
            }
            catch (Exception)
            {
                return;
            }

            await Task.Delay(Math.Clamp(appConfig.RConPollRate, 1000, 10000), token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Asks all networks that are in the settings now, which can change while running, and lets go of those that no
    /// longer are
    /// </summary>
    public async Task UpdateAllAsync(IManager manager, CancellationToken token)
    {
        // nothing to group yet, and parsers may still be loading
        if (!_isStarted && !manager.GetServers().Any())
        {
            return;
        }

        var settings = (configuration.Networks ?? []).DistinctBy(network => network.Address).ToList();

        foreach (var gone in networks.All.Where(known => known.Monitored is not null)
                     .ExceptBy(settings.Select(IdOf), known => known.Id).ToList())
        {
            networks.RemoveGroup(gone.Id);
        }

        await servers.KeepOnlyAsync(manager, settings.Select(IdOf).ToList(), token);
        await Task.WhenAll(settings.Select(async network =>
        {
            try
            {
                await UpdateAsync(manager, network, token);
                _problems.TryRemove(network.Address, out _);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                // what was last known stays, and the servers go on as they are
                var isKnown = _problems.TryGetValue(network.Address, out var last) && last == ex.Message;
                logger.Log(isKnown ? LogLevel.Debug : LogLevel.Warning, ex,
                    "Could not ask the network at {Address} about its servers", network.Address);
                _problems[network.Address] = ex.Message;
            }
        }));
    }

    public string Name => ManagedServers.ManagedBy;

    public bool HasServers => configuration.Networks?.Any(network => network.AddsServers) ?? false;

    public IEnumerable<Task<IReadOnlyList<ServerConfiguration>>> GetServersAsync(IManager manager, CancellationToken token)
    {
        _isStarted = true;
        return (configuration.Networks ?? []).Where(network => network.AddsServers).DistinctBy(network => network.Address)
            .Select(network => AskAtStartAsync(manager, network, token));
    }

    private async Task<IReadOnlyList<ServerConfiguration>> AskAtStartAsync(IManager manager, NetworkConfiguration settings,
        CancellationToken token)
    {
        const int attempts = 3;

        for (var attempt = 1;; attempt++)
        {
            try
            {
                var connection = await GetConnectionAsync(manager, settings, token);
                var network = await NetworkService.ListAsync(connection, token) ??
                              throw new InvalidOperationException("The answer was incomplete");
                return await servers.StartWithAsync(manager, IdOf(settings), settings, network,
                    await ResolveAsync(settings.Address, token));
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                if (attempt == attempts)
                {
                    logger.LogError(ex, "Could not ask the network at {Address} about its servers", settings.Address);
                    throw new ServerException(Text.Loc("PLUGINS_PLULOCITY_NO_ANSWER").FormatExt(settings.Address, ex.Message));
                }
            }
        }
    }

    private async Task<IRConConnection> GetConnectionAsync(IManager manager, NetworkConfiguration settings,
        CancellationToken token)
    {
        var access = (settings.Address, settings.Password, settings.Parser);
        return _connections.TryGetValue(access, out var existing)
            ? existing
            : _connections[access] = await ConnectAsync(manager, settings, token);
    }

    /// <summary>Asks a network about its servers, has them monitored if that is wanted, and groups those that are</summary>
    public async Task UpdateAsync(IManager manager, NetworkConfiguration settings, CancellationToken token)
    {
        var connection = await GetConnectionAsync(manager, settings, token);

        if (await NetworkService.ListAsync(connection, token) is not { } network)
        {
            return;
        }

        var id = IdOf(settings);
        var proxy = await ResolveAsync(settings.Address, token);
        var running = manager.GetServers().ToList();
        var monitored = new Dictionary<string, Server>();

        foreach (var serverId in _groupedSince.Keys.Except(running.Select(server => server.Id)))
        {
            _groupedSince.TryRemove(serverId, out _);
        }

        foreach (var item in network.Servers)
        {
            var match = running.FirstOrDefault(server =>
                settings.Servers?.GetValueOrDefault(item.Name)?.Address is { Length: > 0 } address
                ? KnownNetwork.IsAt(server, address)
                : KnownNetwork.IsGameAddress(server, item.GameAddress, proxy.Address));

            if (match is not null && !monitored.ContainsValue(match))
            {
                monitored[item.Name] = match;
            }
        }

        var handled = await servers.UpdateAsync(manager, id, settings, network, proxy, monitored.Keys, token);
        Warn(manager, settings, network, running, monitored, handled, proxy);

        foreach (var server in networks.Find(id)?.Monitored?.Values.Except(monitored.Values) ?? [])
        {
            NetworkService.Release(server);
        }

        if (monitored.Count == 0)
        {
            networks.RemoveGroup(id);
            return;
        }

        foreach (var (name, server) in monitored)
        {
            _groupedSince.TryAdd(server.Id, timeProvider.GetUtcNow());
            // it can reach the servers from another address than the one in the settings
            server.ProxyAddress = network.Servers.First(item => item.Name == name).ProxyAddress ?? proxy.Address;
            // the servers themselves can only be reached through the network
            server.JoinAddress = new ServerJoinAddress(
                network.Address ?? (proxy.Address.IsInternal() ? manager.ExternalIPAddress : proxy.Address.ToString()),
                network.Port);
        }

        if (networks.Find(id)?.Monitored?.Keys.ToHashSet().SetEquals(monitored.Keys) is not true)
        {
            logger.LogInformation("The network {Network} groups {Servers}", network.Name,
                string.Join(", ", monitored.Select(item => $"{item.Key} ({item.Value.Id})")));
        }

        // slots are those of the view, so without ids nobody can be named to it
        networks.SetGroup(new KnownNetwork(id, network with { CanMove = network.CanMove && network.KnowsIds }, monitored.Values.First(), connection, monitored));
    }

    private void Warn(IManager manager, NetworkConfiguration settings, GameNetwork network, List<Server> servers,
        Dictionary<string, Server> monitored, IReadOnlySet<string> handled, IPEndPoint proxy)
    {
        if (servers.Any(server => KnownNetwork.IsAt(server, settings.Address) ||
                                  KnownNetwork.IsAt(server, proxy.ToString())))
        {
            networks.WarnCountedTwice(manager, network.Name);
        }

        var id = IdOf(settings);

        foreach (var name in monitored.Keys)
        {
            _missingSince.TryRemove((id, name), out _);
        }

        var now = timeProvider.GetUtcNow();
        var missing = network.Servers.Where(server => !monitored.ContainsKey(server.Name) &&
            !handled.Contains(server.Name) && now - _missingSince.GetOrAdd((id, server.Name), now) >= WarningDelay).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        networks.Warn(manager, Text.Loc("PLUGINS_PLULOCITY_WARN_UNMONITORED")
            .FormatExt(network.Name, string.Join(", ", missing.Select(server => server.Name))));

        // not taken for granted: servers on several machines often share a port
        foreach (var server in missing)
        {
            if (IPEndPoint.TryParse(server.GameAddress, out var address) &&
                servers.Except(monitored.Values).FirstOrDefault(other => other.ListenPort == address.Port) is { } similar)
            {
                logger.LogDebug("If {Server} of {Network} is the server monitored at {Address}, say so in the settings " +
                                "of the network, under Servers", server.Name, network.Name, similar.Id);
            }
        }
    }

    private async Task<IRConConnection> ConnectAsync(IManager manager, NetworkConfiguration settings,
        CancellationToken token)
    {
        var parser = string.IsNullOrEmpty(settings.Parser)
            ? CreateParser(manager)
            : manager.AdditionalRConParsers.FirstOrDefault(parser =>
                  parser.Name == settings.Parser || parser.Version == settings.Parser) ??
              throw new InvalidOperationException($"There is no parser called \"{settings.Parser}\"");
        var connection = connectionFactory.CreateConnection(await ResolveAsync(settings.Address, token),
            settings.Password, parser.RConEngine);
        connection.SetConfiguration(parser);
        return connection;
    }

    /// <summary>To ask the network before its game is known, so it takes the answers of all games</summary>
    private static IRConParser CreateParser(IManager manager)
    {
        var parser = manager.GenerateDynamicRConParser("Plulocity");
        parser.Configuration.CommandPrefixes.RConResponse = "\u00ff\u00ff\u00ff\u00ff(\u0001|print)[ \\n]?";
        parser.GameName = Server.Game.T6; // waits for answers in several packets
        return parser;
    }

    private static async Task<IPEndPoint> ResolveAsync(string address, CancellationToken token)
    {
        if (address.Split(':') is not [var host, var port] || !ushort.TryParse(port, out var number))
        {
            throw new FormatException($"\"{address}\" is not an address with a port");
        }

        var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, token);
        return new IPEndPoint(addresses.First(), number);
    }

    public IReadOnlyList<ServerNetwork> GetNetworks() => networks.All.Select(networks.Export).ToList();

    public ServerNetworkMember? Locate(EFClient client) => client.CurrentServer is { } current &&
        networks.FindFor(current) is { } known && known.ServerOf(client) is { } server
            ? networks.Export(known).Servers.First(item => item.Name == server.Name)
            : null;

    public Task<ServerNetworkResult> MoveAsync(EFClient client, ServerNetworkMember destination, CancellationToken token) =>
        Find(destination) is var (known, server) && client.CurrentServer is { } current && networks.FindFor(current)?.Id == known.Id
            ? networks.MoveAsync(known, client, server, token)
            : Task.FromResult(new ServerNetworkResult(false));

    public Task<ServerNetworkResult> SayAsync(ServerNetworkMember server, string message, CancellationToken token) =>
        Find(server) is var (known, item)
            ? networks.SayAsync(known, item, message, token)
            : Task.FromResult(new ServerNetworkResult(false));

    private (KnownNetwork, GameNetworkServer)? Find(ServerNetworkMember server) =>
        networks.Find(server.ServerNetworkId) is { } known &&
        known.Network.Servers.FirstOrDefault(item => item.Name == server.Name) is { } found
            ? (known, found)
            : null;

    public Task OnClientLeft(ClientStateDisposeEvent clientEvent, CancellationToken token)
    {
        var client = clientEvent.Client;

        if (client.IsBot || client.CurrentServer is null || networks.FindFor(client.CurrentServer)?.Monitored is null)
        {
            return Task.CompletedTask;
        }

        foreach (var left in _left.Where(left => timeProvider.GetUtcNow() - left.Value.At > MoveMemory))
        {
            _left.TryRemove(left);
        }

        _left[(client.NetworkId, client.GameName)] = (client, timeProvider.GetUtcNow());
        return Task.CompletedTask;
    }

    public async Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token)
    {
        if (client.CurrentServer is not { } server || networks.FindFor(server) is not { Monitored: { } monitored } known)
        {
            return null;
        }

        var previous = monitored.Values.Where(other => other.Id != server.Id)
            .SelectMany(other => other.GetClientsAsList())
            .Where(other => other.NetworkId == client.NetworkId && other.GameName == client.GameName)
            .MaxBy(other => other.ConnectionTime);
        var isStillThere = previous is not null;
        var leftAt = DateTimeOffset.MinValue;

        if (previous is null && _left.TryGetValue((client.NetworkId, client.GameName), out var left) &&
            timeProvider.GetUtcNow() - left.At < MoveMemory)
        {
            (previous, leftAt) = left;
        }

        // Everyone on a server joins when IW4MAdmin starts. It has not seen any of them before, moved or not.
        if (previous is null && (!_groupedSince.TryGetValue(server.Id, out var since) ||
                                 timeProvider.GetUtcNow() - since < MoveMemory))
        {
            return null;
        }

        string? from;
        var isRescue = false;

        if (await networks.LocateAsync(known, client, token) is { } location)
        {
            from = location.From;
            isRescue = location.IsRescue;
        }
        else
        {
            from = isStillThere || timeProvider.GetUtcNow() - leftAt <= QuickMove
                ? monitored.FirstOrDefault(item => item.Value.Id == previous?.CurrentServer?.Id).Key
                : null;
        }

        var network = networks.Export(known);
        var to = network.Servers.FirstOrDefault(item => item.Monitored?.Id == server.Id);
        // it has to be monitored where they came from, or nobody here has welcomed them yet
        return to is not null && network.Servers.FirstOrDefault(item => item.Name == from) is { Monitored: not null } origin &&
               origin.Name != to.Name
            ? new ClientMove { Network = network, From = origin, To = to, IsRescue = isRescue, PreviousClient = previous }
            : null;
    }
}
