using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Data.Models;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.RCon;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Plugins.Plulocity.Link;

/// <summary>Has a server monitored and controlled through its network's proxy, without RCON and without its log file</summary>
public sealed class LinkConnection(Server server, LinkedServer linked, ApplicationConfiguration appConfig, ILogger logger)
    : IScriptMessageConnection
{
    // the games' own, whatever they were made to show
    internal static readonly Encoding GameText = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private Rcon? _rcon;
    private bool _hasRound;

    // by the visits there were when it was typed, as whoever typed it can be gone by the time it is dealt with
    private readonly ConditionalWeakTable<GameEvent, ulong[]> _typedBy = new();

    public bool IsLive => true;

    public LinkedServer Linked => linked;

    public IRConConnection RemoteConnection => _rcon ??= new Rcon(this);

    public IGameLogReader CreateLogReader(IEventParser eventParser) => new Reader(this, eventParser);

    public Task<IStatusResponse?> GetStatusAsync(CancellationToken token)
    {
        if (!linked.Link.IsConnected)
        {
            // nobody has left because of that, and it may be back in a moment
            return linked.Link.IsLost
                ? throw new NetworkException(linked.Link.Problem ?? "There is no connection with the network")
                : Task.FromResult<IStatusResponse?>(null);
        }

        if (linked.IsRemoved)
        {
            throw new NetworkException($"{linked.Name} is no longer in the network");
        }

        if (linked.Latest is { Online: false } gone)
        {
            throw new NetworkException(gone.Unmanaged ? $"{linked.Name} runs without its agent, so it cannot be controlled" : $"{linked.Name} is down");
        }

        // not before what led to it has been dealt with
        if (linked.Current is not { Online: true } state)
        {
            return Task.FromResult<IStatusResponse?>(null);
        }

        // other plugins have it from the log. Theirs stays if this server does not know
        if (state.Round > 0 || _hasRound)
        {
            server.RoundNumber = state.Round > 0 ? (int)state.Round : null;
            _hasRound = state.Round > 0;
        }

        var status = new Status
        {
            Map = state.Map,
            GameType = state.Mode,
            Hostname = state.Hostname.StripColors().Length > 0 ? state.Hostname : null,
            MaxClients = (int)state.Slots,
            // by who has come and gone, as a state can be from just before that
            Clients = linked.Visits.Values.Select(visit => ClientOf(visit.Id, visit.Name, visit.Slot, visit.Bot, visit.Address, linked.Describe(visit)))
                .OfType<EFClient>().ToArray(),
            RawResponse = []
        };
        return Task.FromResult<IStatusResponse?>(status);
    }

    private sealed class Status : IStatusResponse
    {
        public string? Map { get; init; }
        public string? GameType { get; init; }
        public string? Hostname { get; init; }
        public int? MaxClients { get; init; }
        public required EFClient[] Clients { get; init; }
        public string[] RawResponse { get; set; } = [];
    }

    /// <summary>
    /// A player as the status and the log of a server have them. Bots go by a number made from their name. Null if their id
    /// makes no sense
    /// </summary>
    private EFClient? ClientOf(string id, string name, uint slot, bool isBot, string address, Person? person = null)
    {
        var shown = name.TrimNewLine().TrimColorReset();

        if (IdOf(id, shown, isBot) is not { } networkId)
        {
            logger.LogDebug("{Name} on {Server} has the id {Id}, which is none", shown, linked.Name, id);
            return null;
        }

        var client = new EFClient
        {
            NetworkId = networkId,
            ClientNumber = (int)slot,
            Ping = (int)(person?.Ping ?? 0),
            Score = person?.Score ?? 0,
            State = EFClient.ClientState.Connecting,
            CurrentAlias = new EFAlias
            {
                Name = shown, IPAddress = isBot ? IPAddress.Broadcast.ToString().ConvertToIP() : address.Split(':')[0].ConvertToIP()
            },
            CurrentServer = server,
            GameName = server.GameCode
        };
        client.SetAdditionalProperty("BotGuid", isBot ? "0" : id);
        return client;
    }

    private long? IdOf(string id, string name, bool isBot)
    {
        try
        {
            return isBot || id.Length == 0 || id.IsBotGuid() // as the log parser does
                ? name.GenerateGuidFromString()
                : id.ConvertGuidToLong(server.EventParser?.Configuration.GuidNumberStyle ?? NumberStyles.HexNumber);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The number of a player's visit, which commands about them go by. Null if they have left</summary>
    public ulong? VisitOf(EFClient client) => linked.Visits.Values
        .Where(visit => IdOf(visit.Id, visit.Name.TrimNewLine().TrimColorReset(), visit.Bot) == client.NetworkId)
        .OrderByDescending(visit => visit.Slot == client.ClientNumber).ThenByDescending(visit => visit.Connection)
        .FirstOrDefault()?.Connection;

    private ulong[] VisitsOf(long networkId) => linked.Visits.Values
        .Where(visit => IdOf(visit.Id, visit.Name.TrimNewLine().TrimColorReset(), visit.Bot) == networkId)
        .Select(visit => visit.Connection).ToArray();

    /// <summary>
    /// If it is certain that a command typed in the game is from whom the log says. The log has whatever id a player's
    /// game claims, so with two of the same id it takes both. Not certain until the network says so
    /// </summary>
    public bool IsFromWhoItSays(GameEvent command)
    {
        var people = linked.Latest?.Players;
        return people is not null && _typedBy.TryGetValue(command, out var visits) && visits.Length > 0 &&
               visits.All(visit => people.Any(person => person.Connection == visit && person.Confirmed));
    }

    /// <summary>How a player came to be here, or null if they were here before IW4MAdmin or have left</summary>
    public PlayerJoined? ArrivalOf(EFClient client) => linked.Visits.Values
        .Where(visit => !visit.Bot && IdOf(visit.Id, visit.Name, false) == client.NetworkId).MaxBy(visit => visit.Connection);

    /// <summary>If a player who is gone from here is on their way to another server. The next event is not read before this one is dealt with</summary>
    public bool HasMovedAway(EFClient client) => ArrivalOf(client) is null && linked.LastMovedAway is { Bot: false } visit &&
        IdOf(visit.Id, visit.Name, false) == client.NetworkId;

    // ---- commands ----

    private byte[] Format(string text) => GameText.GetBytes(text.FormatMessageForEngine(server.RconParser?.Configuration));

    public async Task<string[]> ExecuteCommandAsync(string command, CancellationToken token)
    {
        var outcome = await linked.AskAsync("exec", new TextCommand { Text = Format(command), WantsOutput = true }, token);

        if (outcome.IsUnreadable)
        {
            logger.LogDebug("{Server} ran {Command}, but what it answered cannot be read", linked.Name, command);
        }

        return Lines(outcome.Output);
    }

    private static string[] Lines(byte[] output) => GameText.GetString(output).Split('\n').Select(line => line.TrimEnd('\r', '\0'))
        .Where(line => line.Length > 0).ToArray();

    public async Task<Dvar<T>> GetDvarAsync<T>(string name, T? fallbackValue, CancellationToken token)
    {
        string value;

        try
        {
            value = linked.Latest?.Dvars.GetValueOrDefault(name) ??
                    GameText.GetString((await linked.AskAsync("dvar.get", new TextCommand { Text = GameText.GetBytes(name) }, token)).Output);
        }
        catch (NetworkException) when (fallbackValue is not null)
        {
            return new Dvar<T> { Name = name, Value = fallbackValue };
        }

        if (value.EndsWith("^7", StringComparison.Ordinal))
        {
            value = value[..^2];
        }

        // one that is not set and one that is empty look the same
        if (value.Length == 0)
        {
            return fallbackValue is not null || typeof(T) == typeof(string)
                ? new Dvar<T> { Name = name, Value = fallbackValue! }
                : throw new DvarException(Utilities.CurrentLocalization.LocalizationIndex["SERVER_ERROR_DVAR"].FormatExt(name));
        }

        return new Dvar<T> { Name = name, Value = (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture) };
    }

    public async Task SetDvarAsync(string name, object value, CancellationToken token, Action<DateTime>? onSent = null)
    {
        onSent?.Invoke(DateTime.UtcNow);
        await linked.AskAsync("dvar.set", new SetDvar { Name = name, Value = Format(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "") }, token);
    }

    public Task SayAsync(string message, CancellationToken token) =>
        linked.AskAsync("say", new TextCommand { Text = Format(server.MessagePrefix + message) }, token);

    public Task TellAsync(EFClient client, string message, CancellationToken token) => client.IsBot
        ? Task.CompletedTask
        : AskAboutAsync("tell", client, server.MessagePrefix + message, token);

    public Task KickAsync(EFClient client, string reason, CancellationToken token) =>
        AskAboutAsync("kick", client, reason, token);

    public async Task<IReadOnlyDictionary<string, string>?> GetPlayerSettingsAsync(EFClient client, CancellationToken token)
    {
        if (client.IsBot || VisitOf(client) is not { } visit)
        {
            return null;
        }

        try
        {
            var outcome = await linked.AskAsync("player.settings", new PlayerCommand { Connection = visit }, token);
            var settings = Envelope.Read<PlayerSettings>(outcome.Output).Settings;
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // a changed game can have the same one twice
            foreach (var (name, value) in settings)
            {
                result[name] = value;
            }

            return result.Count > 0 ? result : null;
        }
        catch (NetworkException ex) when (HasLeft(visit, ex))
        {
            return null;
        }
    }

    // the server can say so before that they left has been read
    private bool HasLeft(ulong visit, NetworkException problem) =>
        problem is CommandRefusedException { Cause: Cause.NotHere } || !linked.Visits.ContainsKey(visit);

    // they can leave at any moment, and then there is nothing left to do
    private async Task AskAboutAsync(string type, EFClient client, string text, CancellationToken token)
    {
        if (VisitOf(client) is not { } visit)
        {
            logger.LogDebug("No {Command} for {Client}, who is not on {Server} any more", type, client.ToString(), linked.Name);
            return;
        }

        try
        {
            await linked.AskAsync(type, new PlayerCommand { Connection = visit, Text = Format(text) }, token);
        }
        catch (NetworkException ex) when (HasLeft(visit, ex))
        {
            logger.LogDebug(ex, "{Client} left before {Command}", client.ToString(), type);
        }
    }

    public event Action<string, string>? ScriptMessageReceived;

    public Task SendScriptMessageAsync(string channel, string text, CancellationToken token) =>
        linked.AskAsync("script.send", new ScriptMessage { Channel = channel, Text = GameText.GetBytes(text) }, token);

    private void Raise(ScriptMessage message)
    {
        // those about one player are for the network's own plugins
        if (message.Connection != 0)
        {
            return;
        }

        try
        {
            ScriptMessageReceived?.Invoke(message.Channel, GameText.GetString(message.Text));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A message from a script of {Server} on {Channel} could not be handled", linked.Name, message.Channel);
        }
    }

    public void Dispose()
    {
    }

    // ---- what happens ----

    private sealed class Reader(LinkConnection connection, IEventParser parser) : IGameLogReader
    {
        // a command that was typed while IW4MAdmin was away for long is not what anyone still wants
        private static readonly TimeSpan CommandAge = TimeSpan.FromSeconds(60);

        public async IAsyncEnumerable<GameEvent> ReadEventsAsync(Server server, [EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var item in connection.Linked.ReadAsync(token))
            {
                if (item is ScriptMessage message)
                {
                    connection.Raise(message);
                    continue;
                }

                if (Understand(item) is not { } gameEvent)
                {
                    continue;
                }

                if (gameEvent.Type is GameEvent.EventType.Say or GameEvent.EventType.Command)
                {
                    connection.Linked.SaveNow(); // what they typed must not run again
                }

                yield return gameEvent;

                // what they do next is only understood once they are known
                if (item is PlayerJoined or Departure)
                {
                    await gameEvent.WaitAsync(Utilities.DefaultCommandTimeout, token);
                }
            }
        }

        private GameEvent? Understand(object item) => item switch
        {
            PlayerJoined visit => IsIgnored(visit) || ClientOf(visit) is not { } client ? null : Event(GameEvent.EventType.PreConnect, client, true),
            Departure { Visit: var visit } => Listed(visit) is { } client ? Event(GameEvent.EventType.PreDisconnect, client) : null,
            AddressFound { Visit: var visit } => Listed(visit) is { IPAddress: null } && ClientOf(visit) is { } client
                ? Event(GameEvent.EventType.Update, client) : null,
            Renamed { Visit: var visit } => Listed(visit) is not null && ClientOf(visit) is { } client ? Event(GameEvent.EventType.Update, client) : null,
            WrittenLine line => Parse(line),
            _ => null
        };

        private bool IsIgnored(PlayerJoined visit) => visit.Bot && connection.IgnoresBots;

        private EFClient? ClientOf(PlayerJoined visit) => connection.ClientOf(visit.Id, visit.Name, visit.Slot, visit.Bot, visit.Address,
            connection.Linked.Describe(visit));

        private EFClient? Listed(PlayerJoined visit)
        {
            var id = connection.IdOf(visit.Id, visit.Name.TrimNewLine().TrimColorReset(), visit.Bot);
            return connection.Server.GetClientsAsList().FirstOrDefault(client => client.NetworkId == id && client.ClientNumber == visit.Slot) ??
                   (visit.Bot || IsBack(visit) ? null : connection.Server.GetClientsAsList().FirstOrDefault(client => client.NetworkId == id));
        }

        // they can be back in another slot before the server has let go of the old one
        private bool IsBack(PlayerJoined visit) =>
            connection.Linked.Visits.Values.Any(other => other.Connection != visit.Connection && !other.Bot && other.Id == visit.Id);

        private GameEvent Event(GameEvent.EventType type, EFClient client, bool isBlocking = false) => new()
        {
            Type = type,
            Origin = client,
            Owner = connection.Server,
            Source = GameEvent.EventSource.Status,
            IsBlocking = isBlocking,
            Extra = type == GameEvent.EventType.PreConnect ? client.GetAdditionalProperty<string>("BotGuid") : null
        };

        private GameEvent? Parse(WrittenLine line)
        {
            var text = GameText.GetString(line.Text);

            try
            {
                var gameEvent = parser.GenerateGameEvent(text);

                // who comes and goes is told apart from the log, once for each visit
                if (gameEvent is null || gameEvent.Type is GameEvent.EventType.PreConnect or GameEvent.EventType.PreDisconnect)
                {
                    return null;
                }

                if (gameEvent is { Type: GameEvent.EventType.Command, Origin: { } origin })
                {
                    connection._typedBy.AddOrUpdate(gameEvent, connection.VisitsOf(origin.NetworkId));
                }

                return gameEvent.Type is GameEvent.EventType.Say or GameEvent.EventType.Command && connection.Linked.AgeOf(line.At) > CommandAge &&
                       connection.IsCommand(gameEvent.Data)
                    ? null
                    : gameEvent;
            }
            catch (Exception ex)
            {
                connection.Logger.LogError(ex, "Could not parse the line {Line} of {Server}", text, connection.Linked.Name);
                return null;
            }
        }
    }

    private Server Server => server;
    private ILogger Logger => logger;
    private bool IgnoresBots => appConfig.IgnoreBots;
    private bool IsCommand(string? text) => text?.TrimStart('\u0015') is { Length: > 0 } said &&
        new[] { appConfig.CommandPrefix, appConfig.BroadcastCommandPrefix }.Any(prefix => !string.IsNullOrEmpty(prefix) && said.StartsWith(prefix, StringComparison.Ordinal));

    // ---- for plugins that use RCON themselves ----

    private sealed class Rcon(LinkConnection connection) : IRConConnection
    {
        public TimeSpan? LastRtt => connection.Linked.Link.Delay;

        public async Task<string[]> SendQueryAsync(StaticHelpers.QueryType type, string parameters = "",
            CancellationToken token = default, Action<DateTime>? onPacketSent = null)
        {
            if (type is StaticHelpers.QueryType.GET_INFO or StaticHelpers.QueryType.GET_STATUS)
            {
                var state = connection.Linked.Latest ?? throw new NetworkException($"{connection.Linked.Name} is down");
                return [$@"\sv_hostname\{state.Hostname}\hostname\{state.Hostname}\mapname\{state.Map}\gametype\{state.Mode}\g_gametype\{state.Mode}\sv_maxclients\{state.Slots}"];
            }

            onPacketSent?.Invoke(DateTime.UtcNow);
            var outcome = await connection.Linked.AskAsync("exec", new TextCommand
            {
                Text = GameText.GetBytes(type == StaticHelpers.QueryType.SET_DVAR ? $"set {parameters}" : parameters),
                WantsOutput = type != StaticHelpers.QueryType.SET_DVAR
            }, token);
            return Lines(outcome.Output) is { Length: > 0 } lines ? lines : [""];
        }

        public void SetConfiguration(IRConParser config)
        {
        }

        public void Dispose()
        {
        }
    }
}
