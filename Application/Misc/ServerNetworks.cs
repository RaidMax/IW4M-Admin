#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.Misc;

/// <summary>
/// Puts the networks of all providers together. A provider that fails is as good as one that has nothing to say.
/// </summary>
public class ServerNetworks(IEnumerable<IServerNetworkProvider> providers, ILogger<ServerNetworks> logger) : IServerNetworks
{
    private static readonly TimeSpan MoveDetectionTimeout = TimeSpan.FromSeconds(3);
    private readonly ILogger _logger = logger;

    public IReadOnlyList<ServerNetwork> GetAll() => providers.SelectMany(NetworksOf).ToList();

    public ServerNetwork? Find(Server server) => providers
        .Select(provider => Try(provider, () => provider.Find(server), null))
        .FirstOrDefault(network => network is not null);

    public ServerNetworkMember? Locate(EFClient client) => providers
        .Select(provider => Try(provider, () => provider.Locate(client), null))
        .FirstOrDefault(server => server is not null);

    public Task<ServerNetworkResult> MoveAsync(EFClient client, ServerNetworkMember destination, CancellationToken token = default) =>
        RequestAsync(destination, network => network.CanMove,
            provider => provider.MoveAsync(client, destination, token), token);

    public Task<ServerNetworkResult> SayAsync(ServerNetworkMember server, string message, CancellationToken token = default) =>
        RequestAsync(server, network => network.CanMessage, provider => provider.SayAsync(server, message, token), token);

    public async Task<ClientMove?> DetectMoveAsync(EFClient client, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(MoveDetectionTimeout);

        foreach (var provider in providers)
        {
            try
            {
                if (await provider.DetectMoveAsync(client, timeout.Token).WaitAsync(timeout.Token) is { } move)
                {
                    return move;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Provider} could not tell if {Client} was moved", provider.GetType().Name,
                    client.ToString());
            }
        }

        return null;
    }

    public async Task<bool> IsMovingAwayAsync(EFClient client, CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(MoveDetectionTimeout);

        foreach (var provider in providers)
        {
            try
            {
                if (await provider.IsMovingAwayAsync(client, timeout.Token).WaitAsync(timeout.Token))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Provider} could not tell if {Client} is being moved", provider.GetType().Name,
                    client.ToString());
            }
        }

        return false;
    }

    private async Task<ServerNetworkResult> RequestAsync(ServerNetworkMember server, Func<ServerNetwork, bool> isPossible,
        Func<IServerNetworkProvider, Task<ServerNetworkResult>> request, CancellationToken token)
    {
        var provider = providers.FirstOrDefault(provider => NetworksOf(provider)
            .Any(network => network.Id == server.ServerNetworkId && isPossible(network)));

        if (provider is null)
        {
            return new ServerNetworkResult(false);
        }

        try
        {
            return await request(provider);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "{Provider} failed at a request for {Server}", provider.GetType().Name, server.Name);
            return new ServerNetworkResult(false);
        }
    }

    private IReadOnlyList<ServerNetwork> NetworksOf(IServerNetworkProvider provider) =>
        Try(provider, provider.GetNetworks, []);

    private T Try<T>(IServerNetworkProvider provider, Func<T> ask, T otherwise)
    {
        try
        {
            return ask();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Provider} could not tell of its networks", provider.GetType().Name);
            return otherwise;
        }
    }
}
