using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using ProtoBuf;
using SharedLibraryCore.Exceptions;

namespace IW4MAdmin.Plugins.Plulocity.Link;

/// <summary>What a command came to</summary>
/// <param name="Output">what the server printed, in its own encoding</param>
/// <param name="IsUnreadable">it ran, but this game does not let its output be read</param>
/// <param name="Cause">what came in the way. The reason is only for people, as its words can change</param>
public sealed record CommandOutcome(Outcome Outcome, string Reason, byte[] Output, bool IsUnreadable = false, Cause Cause = Cause.Other);

/// <summary>
/// The connection with one network's proxy, which stays open and is made again when it is lost. Everything the servers
/// of the network tell comes through it, and all commands to them go through it.
/// </summary>
public sealed class NetworkLink(LinkAddress line, SavedPositions positions, ILogger logger) : IDisposable
{
    private const int LongestMessage = 1 << 20;
    private const uint ContractVersion = 1;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10), Silence = TimeSpan.FromSeconds(15),
        SignOfLife = TimeSpan.FromSeconds(4), Retry = TimeSpan.FromSeconds(1), CommandTimeout = TimeSpan.FromSeconds(40),
        Patience = TimeSpan.FromSeconds(15);

    /// <summary>How long the proxy may take to name all servers it has, with what happened meanwhile</summary>
    public TimeSpan NamingTime { get; init; } = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, LinkedServer> _servers = new();
    private readonly ConcurrentDictionary<ulong, Asked> _asked = new();
    private readonly SemaphoreSlim _sending = new(1);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SslStream? _stream;
    private ulong _lastRequest;
    private long _lostAt = Stopwatch.GetTimestamp();
    private string? _problem;
    private Task? _running;

    private sealed class Asked
    {
        public TaskCompletionSource<CommandOutcome> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MemoryStream Output { get; } = new();
        public long At { get; } = Stopwatch.GetTimestamp();
    }

    private volatile LinkAddress address = line;
    private volatile string? _shown; // which of its keys the proxy has shown
    private int _connections;

    public LinkAddress Address => address;

    /// <summary>
    /// Goes on with other keys for the same proxy. The servers stay the same ones, so nothing that happens is lost
    /// </summary>
    public void Use(LinkAddress other)
    {
        address = other;

        if (_shown is { } shown && !other.Keys.ContainsKey(shown))
        {
            _ = _stream?.DisposeAsync().AsTask();
        }
    }

    /// <summary>What the proxy said of the network, or null if it has not been reached yet</summary>
    public Hello? Network { get; private set; }

    public bool IsConnected => _stream is not null;

    /// <summary>If it was lost long enough ago that the servers may as well be gone</summary>
    public bool IsLost => !IsConnected && Stopwatch.GetElapsedTime(Volatile.Read(ref _lostAt)) > Patience;

    /// <summary>Why there is no connection, for people to read</summary>
    public string? Problem => IsConnected ? null : _problem;

    /// <summary>How long a command to a server took to be answered lately</summary>
    public TimeSpan? Delay { get; private set; }

    /// <summary>In the order the proxy named them</summary>
    public IReadOnlyList<LinkedServer> Servers => _servers.Values.Where(server => server.Latest is not null)
        .OrderBy(server => server.Number).ToList();

    public LinkedServer? Find(string name) => _servers.GetValueOrDefault(name);

    /// <summary>Remembers where to go on after a restart</summary>
    public void Save() => positions.Save();

    public void Start() => _running ??= Task.Run(() => StayConnectedAsync(_stop.Token));

    /// <summary>Waits until the proxy has told of its servers</summary>
    /// <exception cref="NetworkException">It has not in time</exception>
    public async Task WaitUntilReadyAsync(TimeSpan patience, CancellationToken token)
    {
        try
        {
            await _ready.Task.WaitAsync(patience, token);
        }
        catch (TimeoutException)
        {
            throw new NetworkException(_problem ?? $"The proxy at {address} does not answer");
        }
    }

    /// <exception cref="NetworkException">The network cannot be reached, or the server is down. Whether the command was
    /// carried out is not known if the connection was lost after it was sent, and it must not be sent again</exception>
    public async Task<CommandOutcome> AskAsync<T>(string server, string type, T body, CancellationToken token)
    {
        var request = Interlocked.Increment(ref _lastRequest);
        var asked = _asked[request] = new Asked();

        try
        {
            await SendAsync(new Envelope { Kind = Kind.Command, Server = server, Type = type, Request = request, Body = Envelope.Write(body) }, token);
            var outcome = await asked.Done.Task.WaitAsync(CommandTimeout, token);
            Delay = Stopwatch.GetElapsedTime(asked.At);
            return outcome;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException)
        {
            throw new NetworkException($"The proxy at {address} did not answer");
        }
        finally
        {
            _asked.TryRemove(request, out _);
        }
    }

    private async Task StayConnectedAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await ConnectAsync(token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                var problem = ex is OperationCanceledException ? $"The proxy at {address} does not answer" : ex.Message;

                // the same reason once a second is only worth saying once
                logger.Log(problem == _problem ? LogLevel.Debug : LogLevel.Warning, "No connection with the network at {Address}: {Reason}",
                    address, problem);
                _problem = problem;
            }
            catch (Exception)
            {
                return;
            }

            await Task.Delay(Retry, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ConnectAsync(CancellationToken token)
    {
        using var tcp = new TcpClient { NoDelay = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(ConnectTimeout);
        await tcp.ConnectAsync(address.Host, address.Port, limit.Token);

        // The certificate counts by its fingerprint alone, so there is nothing about it that could run out
        string? shown = null;
        await using var stream = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) =>
        {
            shown = certificate is null ? null : Base64Url.EncodeToString(SHA256.HashData(certificate.GetRawCertData()));
            return shown is not null && address.Keys.ContainsKey(shown);
        });

        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "plulocity",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, limit.Token);
        }
        catch (AuthenticationException) when (shown is not null && !address.Keys.ContainsKey(shown))
        {
            throw new InvalidOperationException($"Whoever answers at {address} is not the proxy that the line in the " +
                "settings is for. If its key was changed, use the line that its command \"tools\" shows now");
        }

        await WriteAsync(stream, new Envelope
        {
            Kind = Kind.Hello,
            Body = Envelope.Write(new Hello
            {
                Version = ContractVersion, Secret = address.Keys[shown!], Software = "IW4MAdmin", From = Positions()
            })
        }, limit.Token);

        if (await ReadAsync(stream, limit.Token) is not { Kind: Kind.Hello } hello)
        {
            throw new InvalidOperationException($"The proxy at {address} does not take the line in the settings. Use the " +
                "one that its command \"tools\" shows for this network");
        }

        Network = hello.Read<Hello>();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _stream = stream;
        _problem = null;
        logger.LogInformation("Connected with the network {Network} at {Address}, which runs {Software}", Network.Network,
            address, Network.Software);
        _shown = shown;
        Interlocked.Increment(ref _connections);
        var signs = SaySignsOfLifeAsync(stop.Token);
        var missing = LetGoOfMissingAsync(stop.Token);

        try
        {
            while (true)
            {
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(token);
                quiet.CancelAfter(Silence);
                Take(await ReadAsync(stream, quiet.Token) ?? throw new IOException("The proxy closed the connection"));
            }
        }
        finally
        {
            _stream = null;
            Volatile.Write(ref _lostAt, Stopwatch.GetTimestamp());
            await stop.CancelAsync();
            await signs.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await missing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            foreach (var (request, asked) in _asked)
            {
                _asked.TryRemove(request, out _);
                asked.Done.TrySetException(new NetworkException(
                    $"The connection with {address} was lost before the answer, so it is not known if this was done"));
            }
        }
    }

    /// <summary>
    /// Goes on where it was, and after a restart where the last one was. A server that is new to IW4MAdmin is left out, and
    /// begins with what happens next.
    /// </summary>
    private List<Position> Positions() => _servers.Values.Where(server => server.Received.Start != 0)
        .Select(server => new Position { Server = server.Name, Start = server.Received.Start, Sequence = server.Received.Sequence })
        .Concat(positions.All.Where(saved => !_servers.TryGetValue(saved.Key, out var known) || known.Received.Start == 0)
            .Select(saved => new Position { Server = saved.Key, Start = saved.Value.Start, Sequence = saved.Value.Sequence }))
        .ToList();

    private void Take(Envelope message)
    {
        switch (message.Kind)
        {
            case Kind.Alive when message.Request != 0:
                _ = SendQuietlyAsync(new Envelope { Kind = Kind.Alive, Request = message.Request });
                break;
            case Kind.Alive when message.Server.Length > 0:
                ServerOf(message.Server).SetClock(message.Read<Alive>().Clock);
                break;
            case Kind.Result:
                TakeResult(message);
                break;
            case Kind.State or Kind.Event when message.Server.Length > 0:
                // before anything else is known of a server that was watched before, those who were on it then are back
                var server = ServerOf(message.Server);
                server.Take(message);

                if (message.Kind == Kind.State)
                {
                    server.NamedIn = _connections;
                    _ready.TrySetResult();
                }

                break;
            case Kind.Event when message.Type == "server.removed":
                if (Find(message.Read<ServerChanged>().Server) is { } gone)
                {
                    LetGoOf(gone);
                }

                break;
        }
    }

    // It is the same one if it comes back, for whoever monitors it
    private void LetGoOf(LinkedServer server)
    {
        server.Remove();
        positions.Forget(server.Name);
    }

    /// <summary>The proxy names all servers it has, so any other was taken out while there was no connection</summary>
    private async Task LetGoOfMissingAsync(CancellationToken token)
    {
        await Task.Delay(NamingTime, token);

        foreach (var server in Servers.Where(server => server.NamedIn != _connections))
        {
            logger.LogInformation("{Server} is no longer in the network at {Address}", server.Name, address);
            LetGoOf(server);
        }
    }

    private LinkedServer ServerOf(string name) =>
        _servers.GetOrAdd(name, _ => new LinkedServer(this, name, _servers.Count, positions, logger));

    private void TakeResult(Envelope message)
    {
        if (!_asked.TryGetValue(message.Request, out var asked))
        {
            return;
        }

        var result = message.Read<Result>();
        asked.Output.Write(result.Output);

        if (!result.More)
        {
            asked.Done.TrySetResult(new CommandOutcome(result.Outcome, result.Reason, asked.Output.ToArray(),
                result.Unreadable, result.Cause));
        }
    }

    private async Task SaySignsOfLifeAsync(CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(SignOfLife, token);
            await SendAsync(new Envelope { Kind = Kind.Alive }, token);
        }
    }

    private async Task SendQuietlyAsync(Envelope message)
    {
        try
        {
            await SendAsync(message, _stop.Token);
        }
        catch (Exception)
        {
            // whoever reads notices that the connection is gone
        }
    }

    private async Task SendAsync(Envelope message, CancellationToken token)
    {
        var stream = _stream ?? throw new NetworkException(Problem ?? $"There is no connection with the network at {address}");
        await _sending.WaitAsync(token);

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(ConnectTimeout);
            await WriteAsync(stream, message, limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            // half a message would make all that follow unreadable
            await stream.DisposeAsync();
            throw new IOException("The proxy does not read what it is sent", ex);
        }
        finally
        {
            _sending.Release();
        }
    }

    private static async Task WriteAsync(SslStream stream, Envelope message, CancellationToken token)
    {
        var body = Envelope.Write(message);
        var packed = new byte[sizeof(int) + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packed, body.Length);
        body.CopyTo(packed, sizeof(int));
        await stream.WriteAsync(packed, token);
        await stream.FlushAsync(token);
    }

    private static async Task<Envelope?> ReadAsync(SslStream stream, CancellationToken token)
    {
        var head = new byte[sizeof(int)];

        try
        {
            await stream.ReadExactlyAsync(head, token);
        }
        catch (EndOfStreamException)
        {
            return null;
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(head);

        if (size > LongestMessage)
        {
            throw new IOException("The proxy sent a message that is too long");
        }

        var body = new byte[size];
        await stream.ReadExactlyAsync(body, token);

        try
        {
            return Envelope.Unpack(body);
        }
        catch (Exception ex) when (ex is ProtoException or InvalidOperationException)
        {
            throw new IOException("The proxy sent a message that cannot be read", ex);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();

        foreach (var server in _servers.Values)
        {
            server.Dispose();
        }

        positions.Save();
    }
}
