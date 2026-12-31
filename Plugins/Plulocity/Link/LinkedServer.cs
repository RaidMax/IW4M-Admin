using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SharedLibraryCore.Exceptions;

namespace IW4MAdmin.Plugins.Plulocity.Link;

/// <summary>
/// One server of a network as its agent and the proxy tell of it. What happened is read in order by whoever monitors the
/// server, and everything about who is on is as of where they are.
/// </summary>
public sealed class LinkedServer : IDisposable
{
    // far more than comes together while IW4MAdmin is busy
    private const int MostWaiting = 100_000;

    // without a reader, such as while IW4MAdmin starts
    private static readonly TimeSpan KeptUnread = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(1);

    private readonly Channel<(Envelope Message, long At)> _waiting = Channel.CreateBounded<(Envelope, long)>(
        new BoundedChannelOptions(MostWaiting) { FullMode = BoundedChannelFullMode.DropOldest });

    private readonly NetworkLink _link;
    private readonly SavedPositions _positions;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<ulong, PlayerJoined> _visits = new();
    private readonly SemaphoreSlim _reading = new(1);
    private (uint Start, ulong Sequence) _handled;
    private DateTime _savedAt;

    public LinkedServer(NetworkLink link, string name, int number, SavedPositions positions, ILogger logger)
    {
        (_link, Name, Number, _positions, _logger) = (link, name, number, positions, logger);

        if (positions.Of(name) is not { } saved)
        {
            return;
        }

        Received = _handled = (saved.Start, saved.Sequence);

        foreach (var player in saved.Players)
        {
            _visits[player.Connection] = player;
        }
    }

    public NetworkLink Link => _link;
    public string Name { get; }
    public int Number { get; }

    /// <summary>The last event that came</summary>
    public (uint Start, ulong Sequence) Received { get; private set; }

    /// <summary>The last state that came</summary>
    public State? Latest { get; private set; }

    /// <summary>The connection in which the proxy last named this server</summary>
    public int NamedIn { get; set; }

    /// <summary>If the network does not have it any more. It can come back</summary>
    public bool IsRemoved { get; private set; }

    public void Remove() => (Latest, IsRemoved) = (null, true);

    /// <summary>The state as of where the reader is, or null if it has some way to go to the first</summary>
    public State? Current { get; private set; }

    /// <summary>Who is on as of where the reader is, by the numbers of their visits</summary>
    public IReadOnlyDictionary<ulong, PlayerJoined> Visits => _visits;

    /// <summary>The last player who left, if they are on their way to another server</summary>
    public PlayerJoined? LastMovedAway { get; private set; }

    // by how much the clock of the server's machine is ahead of ours, in milliseconds. Null until it is known
    private long? _clockAhead;

    /// <param name="time">what time it is on the server's machine now</param>
    public void SetClock(long time) => _clockAhead = time - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// How long ago something happened, by the clock that told when. Zero if nothing is known of that clock, as it must
    /// not be compared with this machine's
    /// </summary>
    public TimeSpan AgeOf(DateTimeOffset at) => _clockAhead is { } ahead
        ? DateTimeOffset.UtcNow.AddMilliseconds(ahead) - at
        : TimeSpan.Zero;

    public void Take(Envelope message)
    {
        if (message.Kind == Kind.State)
        {
            (Latest, IsRemoved) = (message.Read<State>(), false);

            // includes all events before it, so there is nothing to go back to
            if (message.Start != 0 && (message.Start != Received.Start || message.Sequence > Received.Sequence))
            {
                Received = (message.Start, message.Sequence);
            }
        }
        else
        {
            // what was typed must not run again
            if (message.Start == Received.Start && message.Sequence <= Received.Sequence)
            {
                return;
            }

            if (message.Start == Received.Start && message.Sequence > Received.Sequence + 1)
            {
                _logger.LogWarning("{Count} events of {Server} are lost, as they happened too long ago", message.Sequence -
                    Received.Sequence - 1, Name);
            }

            Received = (message.Start, message.Sequence);
        }

        ForgetUnread();
        _waiting.Writer.TryWrite((message, Stopwatch.GetTimestamp()));
    }

    /// <summary>Not every server is read, such as one that IW4MAdmin monitors in another way</summary>
    private void ForgetUnread()
    {
        if (!_waiting.Reader.TryPeek(out var oldest) || Stopwatch.GetElapsedTime(oldest.At) <= KeptUnread || !_reading.Wait(0))
        {
            return;
        }

        try
        {
            // whoever reads later knows who is on by the next state
            while (_waiting.Reader.TryPeek(out oldest) && Stopwatch.GetElapsedTime(oldest.At) > KeptUnread)
            {
                _waiting.Reader.TryRead(out _);
            }
        }
        finally
        {
            _reading.Release();
        }
    }

    /// <summary>
    /// Everything that happens, for one reader at a time. Joins and leaves are complete: also those of players who came
    /// or went while nobody listened, or who were on a server that crashed.
    /// </summary>
    public async IAsyncEnumerable<object> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        // the last one may still be at its last event
        await _reading.WaitAsync(token);

        try
        {
            foreach (var player in _visits.Values)
            {
                player.How = Arrival.Ordinary; // they were here already, however they had come
                yield return player;
            }

            await foreach (var (message, _) in _waiting.Reader.ReadAllAsync(token))
            {
                using var items = Understand(message).GetEnumerator();

                while (Next(items, message) is { } item)
                {
                    yield return item;
                }

                Save();
            }
        }
        finally
        {
            // the last one has been handed out, so it must not come again after a restart
            Remember();
            _positions.Save();
            _reading.Release();
        }
    }

    // one that makes no sense must not keep all others from being read
    private object? Next(IEnumerator<object> items, Envelope message)
    {
        try
        {
            return items.MoveNext() ? items.Current : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not understand {Kind} {Type} of {Server}", message.Kind, message.Type, Name);
            return null;
        }
    }

    private IEnumerable<object> Understand(Envelope message)
    {
        // the game has started again, so nobody who was on before is
        if (message.Start != _handled.Start && message.Start != 0)
        {
            foreach (var visit in _visits.Values.ToList())
            {
                _visits.TryRemove(visit.Connection, out _);
                yield return new Departure(visit);
            }

            _handled = (message.Start, 0);
        }

        if (message.Kind == Kind.State)
        {
            foreach (var item in Reconcile(message))
            {
                yield return item;
            }

            yield break;
        }

        _handled = (message.Start, message.Sequence);

        switch (message.Type)
        {
            case "player.joined":
                var joined = message.Read<PlayerJoined>();

                if (_visits.TryAdd(joined.Connection, joined))
                {
                    yield return joined;
                }

                break;
            case "player.address":
                var address = message.Read<PlayerAddress>();

                if (_visits.TryGetValue(address.Connection, out var known))
                {
                    known.Address = address.Address;
                    yield return new AddressFound(known);
                }

                break;
            case "player.renamed":
                var renamed = message.Read<PlayerRenamed>();

                // bots are known by their names
                if (renamed.Name.Length > 0 && _visits.TryGetValue(renamed.Connection, out var called) && !called.Bot)
                {
                    called.Name = renamed.Name;
                    yield return new Renamed(called);
                }

                break;
            case "player.left":
                var left = message.Read<PlayerLeft>();

                if (_visits.TryRemove(left.Connection, out var gone))
                {
                    LastMovedAway = left.Why == Reason.LeftForAnother ? gone : null;
                    yield return new Departure(gone);
                }

                break;
            case "log":
                yield return new WrittenLine(message.Read<LogLine>().Line, DateTimeOffset.FromUnixTimeMilliseconds(message.At));
                break;
            case "script":
                yield return message.Read<ScriptMessage>();
                break;
        }
    }

    /// <summary>A state includes all events before it, so whoever is not as it says has come or gone unnoticed</summary>
    private IEnumerable<object> Reconcile(Envelope message)
    {
        var state = message.Read<State>();
        Current = state;

        if (!state.Online)
        {
            yield break; // who was on it may be on their way to another server, which says so
        }

        // it can come after events that it does not include yet. There is always another one then
        if (message.Sequence < _handled.Sequence)
        {
            yield break;
        }

        _handled = (message.Start, message.Sequence);

        foreach (var gone in _visits.Values.Where(visit => state.Players.All(player => player.Connection != visit.Connection)).ToList())
        {
            _visits.TryRemove(gone.Connection, out _);
            yield return new Departure(gone);
        }

        // they can change it at any time. Bots are known by theirs
        foreach (var player in state.Players.Where(player => player is { Bot: false, Name.Length: > 0 }))
        {
            if (_visits.TryGetValue(player.Connection, out var visit))
            {
                visit.Name = player.Name;
            }
        }

        foreach (var player in state.Players.Where(player => player.Connection != 0 && !_visits.ContainsKey(player.Connection)))
        {
            var visit = new PlayerJoined
            {
                Connection = player.Connection, Id = player.Id, Name = player.Name, Slot = player.Slot, Bot = player.Bot, Address = player.Address
            };
            _visits[player.Connection] = visit;
            yield return visit;
        }
    }

    /// <summary>What the last state said of a player, or null if it did not have them yet</summary>
    public Person? Describe(PlayerJoined visit) => Current?.Players.FirstOrDefault(player => player.Connection == visit.Connection);

    private void Remember() =>
        _positions.Set(Name, new SavedPosition(_handled.Start, _handled.Sequence, _visits.Values.ToList()));

    private void Save()
    {
        Remember();

        if (DateTime.UtcNow - _savedAt < SaveInterval)
        {
            return;
        }

        _savedAt = DateTime.UtcNow;
        _positions.Save();
    }

    /// <summary>What has been handed out must not come again, even if IW4MAdmin is killed right after</summary>
    public void SaveNow()
    {
        Remember();
        _positions.Save();
    }

    /// <summary>Has the server do something</summary>
    /// <exception cref="NetworkException">It cannot be reached, or did not do it</exception>
    public async Task<CommandOutcome> AskAsync<T>(string type, T body, CancellationToken token)
    {
        var outcome = await _link.AskAsync(Name, type, body, token);
        return outcome.Outcome switch
        {
            Outcome.Done or Outcome.BrokenOff => outcome,
            _ => throw new CommandRefusedException($"{Name}: {outcome.Reason}", outcome.Cause)
        };
    }

    public void Dispose() => _waiting.Writer.TryComplete();
}

/// <summary>A server did not do what it was asked to</summary>
public sealed class CommandRefusedException(string message, Cause cause) : NetworkException(message)
{
    public Cause Cause => cause;
}

/// <summary>Someone has left</summary>
public sealed record Departure(PlayerJoined Visit);

/// <summary>A player's address has become known after they joined</summary>
public sealed record AddressFound(PlayerJoined Visit);

/// <summary>A player goes by another name now</summary>
public sealed record Renamed(PlayerJoined Visit);

/// <summary>A line of the game log, without its end</summary>
public sealed record WrittenLine(byte[] Text, DateTimeOffset At);
