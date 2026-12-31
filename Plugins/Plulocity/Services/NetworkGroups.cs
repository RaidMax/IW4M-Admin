using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Data.Models;
using IW4MAdmin.Plugins.Plulocity.Configuration;
using IW4MAdmin.Plugins.Plulocity.Link;
using IW4MAdmin.Plugins.Plulocity.Models;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using Text = IW4MAdmin.Plugins.Plulocity.Components.Text;

namespace IW4MAdmin.Plugins.Plulocity.Services;

/// <summary>
/// The networks of the plugin's own settings, whose servers are monitored through them. All statistics come from those.
/// The network itself is never a server to IW4MAdmin, so that nothing can count it, and only says what belongs together.
/// </summary>
public class NetworkGroups : IServerNetworkProvider, IServerSource, IGameServerConnectionProvider
{

    /// <summary>How long a server may take to be monitored before anyone is told that it is not</summary>
    public TimeSpan WarningDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long to wait for a network at the start</summary>
    public TimeSpan StartPatience { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Where to remember how far IW4MAdmin has got with each network. Null to not do so</summary>
    public string? PositionsDirectory { get; set; } = Path.Combine(Utilities.OperatingDirectory, "Database", "Plulocity");

    private readonly ILogger<NetworkGroups> _logger;
    private readonly PlulocityConfiguration _configuration;
    private readonly NetworkService _networks;
    private readonly ApplicationConfiguration _appConfig;
    private readonly ManagedServers _servers;
    private readonly TimeProvider _timeProvider;

    private readonly ConcurrentDictionary<string, NetworkLink> _links = new();
    private readonly ConcurrentDictionary<(string NetworkId, string Server), DateTimeOffset> _missingSince = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();
    private CancellationTokenSource? _running;
    private bool _isStarted;

    public NetworkGroups(ILogger<NetworkGroups> logger, PlulocityConfiguration configuration, NetworkService networks,
        ApplicationConfiguration appConfig, ManagedServers servers, TimeProvider timeProvider)
    {
        (_logger, _configuration, _networks, _appConfig, _servers, _timeProvider) = (logger, configuration, networks, appConfig, servers, timeProvider);
        servers.HasSameAddress += (manager, network, server, address) => _networks.Warn(manager,
            Text.Loc("PLUGINS_PLULOCITY_WARN_SAME_ADDRESS").FormatExt(server, network, address));
    }

    /// <summary>Each network by its address, so that it stays the same one when its secret changes</summary>
    private static string IdOf(LinkAddress address) => $"network:{address}";

    private IEnumerable<(NetworkConfiguration Settings, LinkAddress Address)> Configured => (_configuration.Networks ?? [])
        .Select(settings => (settings, Address: LinkAddress.TryParse(settings.Link, out var address) ? address : null))
        .Where(network => network.Address is not null).Select(network => (network.settings, network.Address!))
        .DistinctBy(network => network.Item2.ToString());

    public Task OnLoad(IManager manager, CancellationToken token)
    {
        manager.CommandInterceptors.Add(MayRun);
        _running = CancellationTokenSource.CreateLinkedTokenSource(manager.CancellationToken);
        _running.Token.Register(() =>
        {
            foreach (var link in _links.Values)
            {
                link.Save();
            }
        });
        _ = Task.Run(() => KeepUpdatingAsync(manager, _running.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task OnUnload(IManager manager, CancellationToken token)
    {
        _running?.Cancel();
        manager.CommandInterceptors.Remove(MayRun);

        foreach (var link in _links.Values)
        {
            link.Dispose();
        }

        _links.Clear();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Rights belong to an id, and in some games and in networks without a login anyone can claim that of an admin. So
    /// whoever is not certain to be who they say can only do what every player can
    /// </summary>
    private bool MayRun(GameEvent gameEvent)
    {
        if (gameEvent is not { Type: GameEvent.EventType.Command, Source: GameEvent.EventSource.Log, Extra: Command command,
                Owner.Connection: LinkConnection connection } || !NeedsCertainty(command) || connection.IsFromWhoItSays(gameEvent))
        {
            return true;
        }

        _logger.LogWarning("{Client} on {Server} cannot use {Command}, as it is not certain that their id is theirs",
            gameEvent.Origin?.ToString(), connection.Linked.Name, command.Name);
        return false;
    }

    // some are about rights, or about what belongs to one person, whatever level the settings give them. The last two are not
    // in SharedLibraryCore
    private static bool NeedsCertainty(Command command) => command.Permission > Data.Models.Client.EFClient.Permission.User ||
        command is OwnerCommand or RequestTokenCommand or SetPasswordCommand or RunAsCommand ||
        command.GetType().Name is "ReadMessageCommand" or "ResetStats";

    private async Task KeepUpdatingAsync(IManager manager, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await UpdateAllAsync(manager, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not update the networks");
            }
            catch (Exception)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Takes over what all networks that are in the settings now say, which can change while running, and lets go of
    /// those that no longer are
    /// </summary>
    public async Task UpdateAllAsync(IManager manager, CancellationToken token)
    {
        // nothing to group yet, and parsers may still be loading
        if (!_isStarted && !manager.GetServers().Any())
        {
            return;
        }

        foreach (var wrong in (_configuration.Networks ?? []).Where(settings => !LinkAddress.TryParse(settings.Link, out _)))
        {
            _networks.Warn(manager, Text.Loc("PLUGINS_PLULOCITY_WARN_LINK"));
        }

        var configured = Configured.ToList();
        var ids = configured.Select(network => IdOf(network.Address)).ToList();

        foreach (var gone in _networks.All.ExceptBy(ids, known => known.Id).ToList())
        {
            _networks.RemoveGroup(gone.Id);
        }

        await _servers.KeepOnlyAsync(manager, ids, token);

        foreach (var (id, link) in _links.Where(link => !ids.Contains(link.Key)).ToList())
        {
            _links.TryRemove(id, out _);
            link.Dispose();
        }

        foreach (var (settings, address) in configured)
        {
            try
            {
                await UpdateAsync(manager, settings, address, token);
                _problems.TryRemove(IdOf(address), out _);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                // what was last known stays, and the servers go on as they are
                var isKnown = _problems.TryGetValue(IdOf(address), out var last) && last == ex.Message;
                _logger.Log(isKnown ? LogLevel.Debug : LogLevel.Warning, ex, "Could not take over the network at {Address}", address);
                _problems[IdOf(address)] = ex.Message;
            }
        }
    }

    private NetworkLink Connect(LinkAddress address)
    {
        var id = IdOf(address);

        if (_links.TryGetValue(id, out var existing))
        {
            if (!existing.Address.Keys.OrderBy(key => key.Key).SequenceEqual(address.Keys.OrderBy(key => key.Key)))
            {
                existing.Use(address);
            }

            return existing;
        }

        var file = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address.ToString())))[..16] + ".json";
        var link = new NetworkLink(address, new SavedPositions(PositionsDirectory is { } directory ? Path.Combine(directory, file) : null, _logger), _logger);
        _links[id] = link;
        link.Start();
        return link;
    }

    /// <summary>A network as its proxy last told of it, or null if it has not yet</summary>
    private static GameNetwork? Describe(NetworkLink link)
    {
        if (link.Network is not { } network || link.Servers is not { Count: > 0 } servers)
        {
            return null;
        }

        IPEndPoint.TryParse(network.Address, out var listens);
        // players cannot use an internal address, so it is as good as none
        var address = listens is null || listens.Address.Equals(IPAddress.Any) || listens.Address.IsInternal() ? null : listens.Address.ToString();
        return new GameNetwork(network.Network, network.Role == "run", servers.Select(server =>
        {
            var state = server.Latest!;
            return new GameNetworkServer(server.Name, state.Map, state.Mode, (int)state.Slots, state.Online || state.Unmanaged, state.Open,
                state.First, state.Address, IPAddress.TryParse(state.ProxyAddress, out var proxy) ? proxy : null, state.Unmanaged);
        }).ToList(), listens?.Port, address, network.Game);
    }

    // ---- servers ----

    public bool HasServers => Configured.Any();

    public IEnumerable<Task<IReadOnlyList<ServerConfiguration>>> GetServersAsync(IManager manager, CancellationToken token)
    {
        _isStarted = true;
        var asked = new List<Task<IReadOnlyList<ServerConfiguration>>>();

        // Of two networks with a server at the same address, it is always the first that has it. So they take turns
        foreach (var (settings, address) in Configured)
        {
            Connect(address);
            asked.Add(AskAtStartAsync(manager, settings, address, asked.LastOrDefault() ?? Task.CompletedTask, token));
        }

        return asked;
    }

    private async Task<IReadOnlyList<ServerConfiguration>> AskAtStartAsync(IManager manager, NetworkConfiguration settings,
        LinkAddress address, Task before, CancellationToken token)
    {
        try
        {
            var link = Connect(address);
            await link.WaitUntilReadyAsync(StartPatience, token);
            // each server comes by itself, one right after the other
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return await _servers.StartWithAsync(manager, IdOf(address), settings, Describe(link)!, await ResolveAsync(address, token));
        }
        catch (NetworkException ex)
        {
            throw new ServerException(Text.Loc("PLUGINS_PLULOCITY_NO_ANSWER").FormatExt(address, ex.Message));
        }
    }

    /// <summary>
    /// A server of a network is controlled through it, also if it is in IW4MAdmin's own settings
    /// </summary>
    public async Task<IGameServerConnection?> ConnectAsync(Server server, ServerConfiguration configuration, CancellationToken token)
    {
        var owner = _servers.NetworkOf(configuration.Endpoint);

        foreach (var (settings, address) in Configured.Where(network => owner is null || IdOf(network.Address) == owner))
        {
            if (!_links.TryGetValue(IdOf(address), out var link) || Describe(link) is not { } network)
            {
                continue;
            }

            try
            {
                var proxy = await ResolveAsync(address, token);

                foreach (var item in network.Servers)
                {
                    if (ManagedServers.Configure(server.Manager, settings, network, item, proxy) is { } own && own.Port == configuration.Port &&
                        (own.IPAddress == configuration.IPAddress || own.IPAddress == server.ResolvedIpEndPoint?.Address.ToString()) &&
                        link.Find(item.Name) is { } linked)
                    {
                        return new LinkConnection(server, linked, _appConfig, _logger);
                    }
                }
            }
            catch (Exception ex) when (owner is null && !token.IsCancellationRequested)
            {
                // a mistake in the settings of a network must not keep servers that have nothing to do with it from starting
                _logger.LogWarning(ex, "Could not tell if {Server} is in the network at {Address}", server.ToString(), address);
            }
        }

        return null;
    }

    /// <summary>Has the servers of a network monitored, and groups those that are</summary>
    private async Task UpdateAsync(IManager manager, NetworkConfiguration settings, LinkAddress address, CancellationToken token)
    {
        var link = Connect(address);

        if (Describe(link) is not { } network)
        {
            return;
        }

        var id = IdOf(address);
        var proxy = await ResolveAsync(address, token);
        var running = manager.GetServers().ToList();
        var monitored = network.Servers.Select(item => (item.Name, Server: running.FirstOrDefault(server =>
                server.Connection is LinkConnection connection && connection.Linked == link.Find(item.Name))))
            .Where(item => item.Server is not null).ToDictionary(item => item.Name, item => item.Server!);

        var handled = await _servers.UpdateAsync(manager, id, settings, network, proxy, monitored.Keys, token);
        Warn(manager, id, network, monitored, handled);

        foreach (var server in _networks.Find(id)?.Monitored.Values.Except(monitored.Values) ?? [])
        {
            NetworkService.Release(server);
        }

        if (monitored.Count == 0)
        {
            _networks.RemoveGroup(id);
            return;
        }

        foreach (var (name, server) in monitored)
        {
            // it can reach the servers from another address than the one in the settings
            server.ProxyAddress = network.Servers.First(item => item.Name == name).ProxyAddress ?? proxy.Address;
        }

        if (_networks.Find(id)?.Monitored.Keys.ToHashSet().SetEquals(monitored.Keys) is not true)
        {
            _logger.LogInformation("The network {Network} groups {Servers}", network.Name,
                string.Join(", ", monitored.Select(item => $"{item.Key} ({item.Value.Id})")));
        }

        // the servers themselves can only be reached through the network
        var joinAddress = network.Address ?? (proxy.Address.IsInternal() ? manager.ExternalIPAddress : proxy.Address.ToString());
        _networks.SetGroup(new KnownNetwork(id, network with { Address = joinAddress }, monitored.Values.First(), link, monitored));
    }

    private void Warn(IManager manager, string id, GameNetwork network, Dictionary<string, Server> monitored, IReadOnlySet<string> handled)
    {
        foreach (var name in monitored.Keys)
        {
            _missingSince.TryRemove((id, name), out _);
        }

        foreach (var server in network.Servers.Where(server => server.IsUnmanaged))
        {
            _networks.Warn(manager, Text.Loc("PLUGINS_PLULOCITY_WARN_UNMANAGED").FormatExt(server.Name, network.Name));
        }

        var now = _timeProvider.GetUtcNow();
        var missing = network.Servers.Where(server => !monitored.ContainsKey(server.Name) &&
            !handled.Contains(server.Name) && now - _missingSince.GetOrAdd((id, server.Name), now) >= WarningDelay).ToList();

        if (missing.Count > 0)
        {
            _networks.Warn(manager, Text.Loc("PLUGINS_PLULOCITY_WARN_UNMONITORED")
                .FormatExt(network.Name, string.Join(", ", missing.Select(server => server.Name))));
        }
    }

    private static async Task<IPEndPoint> ResolveAsync(LinkAddress address, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(address.Host, AddressFamily.InterNetwork, token);
        return new IPEndPoint(addresses.First(), address.Port);
    }

    // ---- for the rest of IW4MAdmin ----

    public IReadOnlyList<ServerNetwork> GetNetworks() => _networks.All.Select(_networks.Export).ToList();

    /// <summary>
    /// Players cannot use the address that a server of a network is monitored at, so it is part of one for as long as it is
    /// monitored, also if nothing is known of that network yet. One that is in IW4MAdmin's own settings shows by its connection
    /// </summary>
    public ServerNetwork? Find(Server server)
    {
        var networkId = server.Connection is LinkConnection connection ? IdOf(connection.Linked.Link.Address) : _servers.NetworkOf(server.Id);

        return (_networks.FindFor(server) ?? _networks.Find(networkId)) is { } known ? _networks.Export(known)
            : networkId is null ? null
            : new ServerNetwork { Id = networkId, Name = networkId };
    }

    public ServerNetworkMember? Locate(EFClient client) => client.CurrentServer is { } current &&
        _networks.FindFor(current) is { } known && known.ServerOf(client) is { } server
            ? _networks.Export(known).Servers.First(item => item.Name == server.Name)
            : null;

    public Task<ServerNetworkResult> MoveAsync(EFClient client, ServerNetworkMember destination, CancellationToken token) =>
        Find(destination) is var (known, server) && client.CurrentServer is { } current && _networks.FindFor(current)?.Id == known.Id
            ? _networks.MoveAsync(known, client, server, token)
            : Task.FromResult(new ServerNetworkResult(false));

    public Task<ServerNetworkResult> SayAsync(ServerNetworkMember server, string message, CancellationToken token) =>
        Find(server) is var (known, item)
            ? _networks.SayAsync(known, item, message)
            : Task.FromResult(new ServerNetworkResult(false));

    private (KnownNetwork, GameNetworkServer)? Find(ServerNetworkMember server) =>
        _networks.Find(server.ServerNetworkId) is { } known &&
        known.Network.Servers.FirstOrDefault(item => item.Name == server.Name) is { } found
            ? (known, found)
            : null;

    /// <summary>The server says so when they join, so there is nothing to work out</summary>
    public Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token)
    {
        if (client.CurrentServer is not { Connection: LinkConnection connection } server || _networks.FindFor(server) is not { } known ||
            connection.ArrivalOf(client) is not { How: not Arrival.Ordinary } arrival)
        {
            return Task.FromResult<ClientMove?>(null);
        }

        var network = _networks.Export(known);
        var to = network.Servers.FirstOrDefault(item => item.Monitored?.Id == server.Id);
        // it has to be monitored where they came from, or nobody here has welcomed them yet
        return Task.FromResult(to is not null && network.Servers.FirstOrDefault(item => item.Name == arrival.From) is { Monitored: not null } origin &&
                               origin.Name != to.Name
            ? new ClientMove { Network = network, From = origin, To = to, IsRescue = arrival.How == Arrival.Rescued }
            : null);
    }

    public Task<bool> IsMovingAwayAsync(EFClient client, CancellationToken token) =>
        Task.FromResult(client.CurrentServer is { Connection: LinkConnection connection } && connection.HasMovedAway(client));
}
