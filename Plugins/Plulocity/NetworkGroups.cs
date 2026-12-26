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
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using WebCommon.Services;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// The networks of the plugin's own settings, whose real servers are monitored. All statistics come from those. The
/// network itself is never a server to IW4MAdmin, so that nothing can count it, and only says what belongs together.
/// </summary>
public class NetworkGroups(ILogger<NetworkGroups> logger, PlulocityConfiguration configuration,
    IRConConnectionFactory connectionFactory, NetworkService networks, ApplicationConfiguration appConfig)
    : IServerGroupProvider, IClientMoveDetector
{
    private static readonly TimeSpan MoveMemory = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan QuickMove = TimeSpan.FromSeconds(10);

    /// <summary>How long servers may take to be monitored after the start, before anyone is told that they are not</summary>
    public TimeSpan WarningDelay { get; set; } = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<NetworkConfiguration, IRConConnection> _connections = new();
    private readonly ConcurrentDictionary<(long NetworkId, Reference.Game Game), (EFClient Client, DateTime At)> _left = new();
    private readonly ConcurrentDictionary<string, DateTime> _groupedSince = new();
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private CancellationTokenSource? _running;

    public static string IdOf(NetworkConfiguration network) => $"network:{network.Address}";

    public Task OnLoad(IManager manager, CancellationToken token)
    {
        _running = CancellationTokenSource.CreateLinkedTokenSource(manager.CancellationToken);

        foreach (var network in configuration.Networks)
        {
            _ = Task.Run(() => KeepAskingAsync(manager, network, _running.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public Task OnUnload(IManager manager, CancellationToken token)
    {
        _running?.Cancel();
        return Task.CompletedTask;
    }

    private async Task KeepAskingAsync(IManager manager, NetworkConfiguration network, CancellationToken token)
    {
        var lastProblem = "";

        while (!token.IsCancellationRequested)
        {
            try
            {
                await UpdateAsync(manager, network, token);
                lastProblem = "";
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                // what was last known stays, and the servers go on as they are
                logger.Log(ex.Message == lastProblem ? LogLevel.Debug : LogLevel.Warning, ex,
                    "Could not ask the network at {Address} about its servers", network.Address);
                lastProblem = ex.Message;
            }
            catch (Exception)
            {
                return;
            }

            await Task.Delay(Math.Clamp(appConfig.RConPollRate, 1000, 10000), token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Asks a network about its servers, and groups those that are monitored</summary>
    public async Task UpdateAsync(IManager manager, NetworkConfiguration settings, CancellationToken token)
    {
        var connection = _connections.TryGetValue(settings, out var existing)
            ? existing
            : _connections[settings] = await ConnectAsync(manager, settings, token);

        if (await NetworkService.ListAsync(connection, token) is not { } network)
        {
            return;
        }

        var id = IdOf(settings);
        var proxy = await ResolveAsync(settings.Address, token);
        var servers = manager.GetServers().ToList();
        var monitored = new Dictionary<string, Server>();

        foreach (var item in network.Servers)
        {
            var match = servers.FirstOrDefault(server => settings.Servers.TryGetValue(item.Name, out var address)
                ? KnownNetwork.IsAt(server, address)
                : KnownNetwork.IsGameAddress(server, item.GameAddress, proxy.Address));

            if (match is not null && !monitored.ContainsValue(match))
            {
                monitored[item.Name] = match;
            }
        }

        Warn(manager, settings, network, servers, monitored, proxy);

        foreach (var server in networks.Find(id)?.Monitored?.Values.Except(monitored.Values) ?? [])
        {
            server.JoinAddress = null;
        }

        if (monitored.Count == 0)
        {
            networks.RemoveGroup(id);
            return;
        }

        foreach (var server in monitored.Values)
        {
            _groupedSince.TryAdd(server.Id, DateTime.UtcNow);
            // the servers themselves can only be reached through the network
            server.JoinAddress = new ServerJoinAddress(
                network.Address ?? (proxy.Address.IsInternal() ? manager.ExternalIPAddress : proxy.Address.ToString()),
                network.Port);
        }

        networks.SetGroup(new KnownNetwork(id, network, monitored.Values.First(), connection, monitored));
    }

    private void Warn(IManager manager, NetworkConfiguration settings, GameNetwork network, List<Server> servers,
        Dictionary<string, Server> monitored, IPEndPoint proxy)
    {
        if (servers.Any(server => KnownNetwork.IsAt(server, settings.Address) ||
                                  KnownNetwork.IsAt(server, proxy.ToString())))
        {
            networks.WarnCountedTwice(manager, network.Name);
        }

        if (DateTime.UtcNow - _startedAt < WarningDelay)
        {
            return;
        }

        var missing = network.Servers.Where(server => !monitored.ContainsKey(server.Name)).ToList();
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
        var parser = manager.AdditionalRConParsers.FirstOrDefault(parser =>
                         parser.Name == settings.Parser || parser.Version == settings.Parser) ??
                     throw new InvalidOperationException($"There is no parser called \"{settings.Parser}\"");
        var connection = connectionFactory.CreateConnection(await ResolveAsync(settings.Address, token),
            settings.Password, parser.RConEngine);
        connection.SetConfiguration(parser);
        return connection;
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

    public IEnumerable<ServerGroup> GetGroups() => networks.Groups.Select(known => new ServerGroup
    {
        Id = known.Id,
        Name = known.Network.Name,
        ServerIds = known.Network.Servers.Select(known.MonitoredAs).OfType<Server>().Select(server => server.Id).ToList(),
        DisplayMap = networks.Summarize(known.Host, known.Network)
    });

    public Task OnClientLeft(ClientStateDisposeEvent clientEvent, CancellationToken token)
    {
        var client = clientEvent.Client;

        if (client.IsBot || client.CurrentServer is null || networks.FindFor(client.CurrentServer)?.Monitored is null)
        {
            return Task.CompletedTask;
        }

        foreach (var left in _left.Where(left => DateTime.UtcNow - left.Value.At > MoveMemory))
        {
            _left.TryRemove(left);
        }

        _left[(client.NetworkId, client.GameName)] = (client, DateTime.UtcNow);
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
        var leftAt = DateTime.MinValue;

        if (previous is null && _left.TryGetValue((client.NetworkId, client.GameName), out var left) &&
            DateTime.UtcNow - left.At < MoveMemory)
        {
            (previous, leftAt) = left;
        }

        // Everyone on a server joins when IW4MAdmin starts. It has not seen any of them before, moved or not.
        if (previous is null && (!_groupedSince.TryGetValue(server.Id, out var since) ||
                                 DateTime.UtcNow - since < MoveMemory))
        {
            return null;
        }

        if (await networks.LocateAsync(known, client, token) is { } location)
        {
            // where they came from has to be monitored, or nobody here has welcomed them yet
            return location.From.Length > 0 && (previous is not null || monitored.ContainsKey(location.From))
                ? new ClientMove(location.From, previous)
                : null;
        }

        if (previous?.CurrentServer is not { } from || from.Id == server.Id ||
            !isStillThere && DateTime.UtcNow - leftAt > QuickMove)
        {
            return null;
        }

        return new ClientMove(monitored.FirstOrDefault(item => item.Value.Id == from.Id).Key ?? from.ServerName, previous);
    }
}
