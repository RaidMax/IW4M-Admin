#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.3.22.1-preview

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Models;
using Data.Models.Client.Stats;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events.Game;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;
using EFClient = SharedLibraryCore.Database.Models.EFClient;
using Game = SharedLibraryCore.Server.Game;

/// <summary>
/// Game Interface Plugin - Provides bidirectional communication between IW4MAdmin and
/// game server GSC scripts via dvars, a file-based bus, or messages where the server's connection carries them.
/// </summary>
public sealed class GameInterfacePlugin : IPluginV2
{
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static void RegisterDependencies(IServiceCollection serviceCollection)
    {
        serviceCollection.AddConfiguration<GameInterfaceConfig>(
            "GameInterfaceSettings",
            new GameInterfaceConfig());
        serviceCollection.AddSingleton<GameInterfaceState>();
    }

    public string Name => "Game Interface";
    public string Author => "RaidMax";
    public string Version => "3.0";

    private readonly ILogger<GameInterfacePlugin> _logger;
    private readonly GameInterfaceConfig _config;
    private readonly GameInterfaceState _state;
    private readonly ITranslationLookup _translationLookup;
    private readonly IManager _manager;
    private readonly IMetaServiceV2 _metaService;
    private readonly IDatabaseContextFactory _contextFactory;
    private readonly IScriptCommandFactory _scriptCommandFactory;

    private const string IntegrationEnabledDvar = "sv_iw4madmin_integration_enabled";
    private const char GroupSeparator = '\x1d';
    private const char RecordSeparator = '\x1e';
    private const char UnitSeparator = '\x1f';

    private static readonly TimeSpan AskAgainAfter = TimeSpan.FromSeconds(15);

    public GameInterfacePlugin(
        ILogger<GameInterfacePlugin> logger,
        GameInterfaceConfig config,
        GameInterfaceState state,
        ITranslationLookup translationLookup,
        IManager manager,
        IMetaServiceV2 metaService,
        IDatabaseContextFactory contextFactory,
        IScriptCommandFactory scriptCommandFactory)
    {
        _logger = logger;
        _config = config;
        _state = state;
        _translationLookup = translationLookup;
        _manager = manager;
        _metaService = metaService;
        _contextFactory = contextFactory;
        _scriptCommandFactory = scriptCommandFactory;

        IManagementEventSubscriptions.ClientStateInitialized += OnClientEnteredMatch;
        IManagementEventSubscriptions.ClientMoved += OnClientEnteredMatch;
        IGameServerEventSubscriptions.MonitoringStarted += OnServerMonitoringStart;
        IGameServerEventSubscriptions.ServerRemoved += OnServerRemoved;
        IGameEventSubscriptions.MatchStarted += OnMatchStart;
        IManagementEventSubscriptions.ClientPenaltyAdministered += OnPenalty;

        // Start loops for any servers already running (handles hot-reload scenario
        // where MonitoringStarted won't re-fire for existing servers)
        foreach (var server in _manager.GetServers().OfType<Server>())
        {
            InitializeServer(server);
        }

        _logger.LogInformation("[GameInterface] {Name} {Version} by {Author} loaded. PollingRate={PollingRate}ms",
            Name, Version, Author, _config.PollingRate);
    }

    #region Event Handlers

    private Task OnClientEnteredMatch(ClientStateEvent clientEvent, CancellationToken token)
    {
        var server = clientEvent.Client.CurrentServer;
        var serverState = _state.GetServerState(server.Id);

        if (serverState is null)
        {
            InitializeServer(server);
        }
        else if (serverState.LoopTask is null or { IsCompleted: true })
        {
            _logger.LogDebug("[GameInterface] restarting loop for {ServerId}", server.Id);
            StartLoop(server, serverState);
        }

        return Task.CompletedTask;
    }

    private Task OnPenalty(ClientPenaltyEvent penaltyEvent, CancellationToken token)
    {
        if (penaltyEvent.Penalty.Type != EFPenalty.PenaltyType.Warning || !penaltyEvent.Client.IsIngame)
            return Task.CompletedTask;

        SendScriptCommand(penaltyEvent.Client.CurrentServer, "Alert",
            penaltyEvent.Penalty.Punisher as EFClient, penaltyEvent.Client,
            new Dictionary<string, string>
            {
                ["alertType"] = (_translationLookup["GLOBAL_WARNING"] ?? "Warning") + "!",
                ["message"] = penaltyEvent.Penalty.Offense
            });

        return Task.CompletedTask;
    }

    private Task OnServerMonitoringStart(MonitorStartEvent monitorStartEvent, CancellationToken token)
    {
        if (monitorStartEvent.Server is Server server)
            InitializeServer(server);
        return Task.CompletedTask;
    }

    private Task OnServerRemoved(ServerRemoveEvent serverRemovedEvent, CancellationToken token)
    {
        var serverId = serverRemovedEvent.Server.Id;
        var serverState = _state.GetServerState(serverId);
        if (serverState is not null)
        {
            _logger.LogInformation("[GameInterface] cleaning up server state for removed server {ServerId}", serverId);
            serverState.Dispose();
            _state.RemoveServerState(serverId);
        }

        return Task.CompletedTask;
    }

    private Task OnMatchStart(MatchStartEvent matchStartEvent, CancellationToken token)
    {
        if (_state.GetServerState(matchStartEvent.Server.Id) is not { Bus.LastsForMatchOnly: true } state) return Task.CompletedTask;

        state.ChooseBus(null);

        // with nobody on, nothing is sent, and one is enough for all the maps until somebody comes
        state.Send(FormatEventMessage(true, "GetBusModeRequested", null, -1, -1, []), onlyOnce: true);
        return Task.CompletedTask;
    }

    #endregion

    #region Server Loop

    private void InitializeServer(Server server)
    {
        _state.GetServerState(server.Id)?.Dispose();
        var state = new ServerState(server);
        _state.SetServerState(server.Id, state);
        _logger.LogDebug("[GameInterface] initializing game interface for {ServerId}", server.Id);
        StartLoop(server, state);
    }

    private void StartLoop(Server server, ServerState state)
    {
        state.Stop();
        state.LoopCts = CancellationTokenSource.CreateLinkedTokenSource(_manager.CancellationToken);
        state.LoopTask = Task.Run(() => RunServerLoopAsync(server, state, state.LoopCts.Token));
    }

    private async Task RunServerLoopAsync(Server server, ServerState state, CancellationToken token)
    {
        try
        {
            // Phase 1: Check if GSC integration is enabled on this server
            var enabledDvar = await server.GetDvarAsync(IntegrationEnabledDvar, "", token);

            if (enabledDvar?.Value != "1")
            {
                _logger.LogInformation("[GameInterface] gsc integration is disabled for {Server}", server.Id);
                return;
            }

            _logger.LogInformation("[GameInterface] gsc integration is enabled for {Server}", server.Id);

            state.Enabled = true;

            // todo: this might not work for all games
            server.RconParser.Configuration.FloodProtectInterval = 150;

            await state.StartBusAsync(FormatEventMessage(true, "GetBusModeRequested", null, -1, -1, null), token);

            // Request bus mode and available commands from the game
            QueueEventMessage(server, true, "GetBusModeRequested", null, null, null,
                new Dictionary<string, string>());
            QueueEventMessage(server, true, "GetCommandsRequested", null, null, null,
                new Dictionary<string, string>());

            // Phase 2: Main polling loop
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(state.Bus.Interval ?? TimeSpan.FromMilliseconds(CalculateDelay(server)), token);

                if (state.Bus.PausesWithoutPlayers && server.ConnectedClients.Count == 0 && !Utilities.IsDevelopment)
                {
                    _logger.LogDebug("[GameInterface] no clients connected, pausing loop for {ServerId}", server.Id);
                    return; // loop exits; OnClientEnteredMatch will restart it
                }

                await ExchangeAsync(server, state, token);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("[GameInterface] loop cancelled for {ServerId}", server.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError("[GameInterface] loop terminated unexpectedly for {ServerId}: {Exception}",
                server.Id, ex.ToString());
        }
        finally
        {
            _logger.LogDebug("[GameInterface] loop exited for {ServerId}", server.Id);
        }
    }

    private async Task ExchangeAsync(Server server, ServerState state, CancellationToken token)
    {
        try
        {
            // an answer can get lost while a map loads, and scripts can be updated at any time
            if (state.IsUpToDate != true && DateTime.UtcNow - state.AskedAt >= AskAgainAfter)
            {
                state.AskedAt = DateTime.UtcNow;
                state.Send(FormatEventMessage(true, "GetBusModeRequested", null, -1, -1, []), onlyOnce: true);
            }

            // what is received may choose another bus, which goes on with what this one has not sent
            var bus = state.Bus;

            foreach (var input in await bus.ReceiveAsync(token))
            {
                _logger.LogDebug("[GameInterface] received data from {ServerId}: {Input}", server.Id, input);

                try
                {
                    await ProcessEventMessageAsync(input, server, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // those received with it are still dealt with
                    _logger.LogWarning("[GameInterface] could not process a message from {ServerId}: {Exception}",
                        server.Id, ex.ToString());
                }
            }

            await bus.SendPendingAsync(token);
        }
        catch (OperationCanceledException)
        {
            throw;
        } // let the outer loop handle cancellation
        catch (Exception ex)
        {
            _logger.LogWarning("[GameInterface] data could not be exchanged with {ServerId}: {Exception}",
                server.Id, ex.ToString());
        }
    }

    #endregion

    #region Event Message Processing

    private async Task ProcessEventMessageAsync(string input, IGameServer server, CancellationToken token)
    {
        var eventData = ParseEvent(input);

        _logger.LogDebug("[GameInterface] processing {EventType} {SubType} {ClientNumber}",
            eventData.EventType, eventData.SubType, eventData.ClientNumber);

        switch (eventData.EventType)
        {
            // their own commands are still taken, so that whoever uses one hears why it does nothing
            case not ("RegisterCommandRequested" or "GetBusModeRequested") when _state.GetServerState(server.Id) is { IsUpToDate: false }:
                break;
            case "ClientDataRequested":
                await HandleClientDataRequestedAsync(eventData, server, token);
                break;
            case "SetClientDataRequested":
                await HandleSetClientDataRequestedAsync(eventData, server, token);
                break;
            case "UrlRequested":
                await HandleUrlRequestedAsync(eventData, server, token);
                break;
            case "RegisterCommandRequested":
                HandleRegisterCommandRequested(eventData);
                break;
            case "GetBusModeRequested":
                HandleGetBusModeRequested(eventData, server);
                break;
        }
    }

    private async Task HandleClientDataRequestedAsync(GameInterfaceEvent eventData, IGameServer server,
        CancellationToken token)
    {
        var clientNumber = int.TryParse(eventData.ClientNumber, out var cn) ? cn : -1;
        var client = server.ConnectedClients.FirstOrDefault(c => c.ClientNumber == clientNumber);

        if (client is null)
        {
            _logger.LogWarning("[GameInterface] could not find client slot {ClientNumber} when processing {EventType}",
                eventData.ClientNumber, eventData.EventType);
            QueueEventMessage(server, false, "ClientDataReceived", "Fail", null, null,
                new Dictionary<string, string> { ["ClientNumber"] = eventData.ClientNumber ?? "" });
            return;
        }

        _logger.LogDebug("[GameInterface] Found client {Name}", client.Name);

        Dictionary<string, string> data;

        if (eventData.SubType == "Meta")
        {
            var metaKey = eventData.Data?.ToString() ?? "";
            var meta = await _metaService.GetPersistentMeta(metaKey, client.ClientId, token);
            data = new Dictionary<string, string> { [metaKey] = meta?.Value ?? "" };
        }
        else
        {
            var clientStats = await GetClientStatsAsync(client.ClientId, server.LegacyDatabaseId, token);
            var tagMeta = await _metaService.GetPersistentMetaByLookup(
                "ClientTagV2", "ClientTagNameV2", client.ClientId, token);

            data = new Dictionary<string, string>
            {
                ["level"] = client.Level.ToString(),
                ["clientId"] = client.ClientId.ToString(CultureInfo.InvariantCulture),
                ["lastConnection"] = client.TimeSinceLastConnectionString,
                ["tag"] = tagMeta?.Value ?? "",
                ["performance"] = (clientStats?.Performance ?? 200.0).ToString("F1", CultureInfo.InvariantCulture),
                ["ipAddress"] = client.IPAddressString
            };
        }

        QueueEventMessage(server, false, "ClientDataReceived", eventData.SubType, client, null, data);
    }

    private async Task HandleSetClientDataRequestedAsync(GameInterfaceEvent eventData, IGameServer server,
        CancellationToken token)
    {
        var clientNumber = int.TryParse(eventData.ClientNumber, out var cn) ? cn : -1;
        var client = server.ConnectedClients.FirstOrDefault(c => c.ClientNumber == clientNumber);
        var dataDict = eventData.Data as Dictionary<string, string?>;

        var clientId = client?.ClientId
                       ?? (dataDict is not null
                           && dataDict.TryGetValue("clientId", out var idStr)
                           && int.TryParse(idStr, out var parsed)
                           ? parsed
                           : -1);

        _logger.LogDebug("[GameInterface] clientId={ClientId}", clientId);

        if (clientId < 0)
        {
            _logger.LogWarning(
                "[GameInterface] could not find client slot {ClientNumber} when processing {EventType}: {EventData}",
                eventData.ClientNumber, eventData.EventType, eventData.Data);
            QueueEventMessage(server, false, "SetClientDataCompleted", "Meta", null, null,
                new Dictionary<string, string>
                {
                    ["ClientNumber"] = eventData.ClientNumber ?? "",
                    ["status"] = "Fail"
                });
            return;
        }

        if (eventData.SubType != "Meta" || dataDict is null
                                        || !dataDict.TryGetValue("value", out var value)
                                        || !dataDict.TryGetValue("key", out var key))
        {
            return;
        }

        var status = "Complete";

        try
        {
            _logger.LogDebug("[GameInterface] key={Key}, value={Value}, direction={Direction}",
                key, value, dataDict.GetValueOrDefault("direction"));

            if (dataDict.TryGetValue("direction", out var direction) && direction is not null)
            {
                if (int.TryParse(value, out var parsedValue))
                {
                    if (direction == "increment")
                        await _metaService.IncrementPersistentMeta(key, parsedValue, clientId, token);
                    else
                        await _metaService.DecrementPersistentMeta(key, parsedValue, clientId, token);
                }
            }
            else
            {
                await _metaService.SetPersistentMeta(key, value, clientId, token);
            }

            if (key == "PersistentClientGuid" && client is not null)
            {
                _manager.QueueEvent(new ClientPersistentIdReceiveEvent(client, value));
            }
        }
        catch (Exception error)
        {
            status = "Fail";
            _logger.LogError("[GameInterface] could not persist client meta {Key}={Value} {Error} for {Client}",
                key, value, error.ToString(), clientId);
        }

        QueueEventMessage(server, false, "SetClientDataCompleted", "Meta", null, null,
            new Dictionary<string, string>
            {
                ["ClientNumber"] = eventData.ClientNumber ?? "",
                ["status"] = status
            });
    }

    private async Task HandleUrlRequestedAsync(GameInterfaceEvent eventData, IGameServer server,
        CancellationToken token)
    {
        var dataDict = eventData.Data as Dictionary<string, string>;
        if (dataDict is null || !dataDict.TryGetValue("url", out var url) || string.IsNullOrEmpty(url))
        {
            _logger.LogWarning("[GameInterface] no url provided for gamescript web request");
            return;
        }

        var method = dataDict.GetValueOrDefault("method") ?? "GET";
        var contentType = dataDict.GetValueOrDefault("contentType") ?? "text/plain";
        var body = dataDict.GetValueOrDefault("body");
        var headerString = dataDict.GetValueOrDefault("headers");

        _logger.LogDebug("[GameInterface] making gamescript web request {Url} {Method}", url, method);

        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), url);

            if (headerString is not null)
            {
                foreach (var (name, value) in ParseHeaders(headerString))
                {
                    if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        contentType = value;
                    else
                        request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, contentType);

            using var response = await HttpClient.SendAsync(request, token);
            var responseString = await response.Content.ReadAsStringAsync(token);

            _logger.LogDebug("[GameInterface] web response length={Length}", responseString.Length);

            var cleaned = responseString
                .Replace("\n", "", StringComparison.Ordinal)
                .Replace("\t", "", StringComparison.Ordinal);

            const int chunkSize = 800;
            const int maxChunks = 10;
            var chunks = ChunkString(cleaned, chunkSize);

            if (chunks.Count > maxChunks)
            {
                _logger.LogWarning("[GameInterface] response chunks exceed max ({Max}), truncating", maxChunks);
                chunks = chunks.Take(maxChunks).ToList();
            }

            var entity = dataDict.GetValueOrDefault("entity") ?? "";
            for (var i = 0; i < chunks.Count; i++)
            {
                QueueEventMessage(server, false, "UrlRequestCompleted", null, null, null,
                    new Dictionary<string, string>
                    {
                        ["entity"] = entity,
                        ["remaining"] = (chunks.Count - (i + 1)).ToString(CultureInfo.InvariantCulture),
                        ["response"] = chunks[i]
                    });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("[GameInterface] web request failed: {Exception}", ex.ToString());

            // the script waits for an answer
            QueueEventMessage(server, false, "UrlRequestCompleted", null, null, null,
                new Dictionary<string, string>
                {
                    ["entity"] = dataDict.GetValueOrDefault("entity") ?? "",
                    ["remaining"] = "0",
                    ["response"] = "error"
                });
        }
    }

    /// <summary>Reads "name:value,name:value,". A value cannot have a comma</summary>
    internal static IEnumerable<(string Name, string Value)> ParseHeaders(string headers) =>
        headers.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(header => header.Split(':', 2, StringSplitOptions.TrimEntries))
            .Where(header => header.Length == 2)
            .Select(header => (header[0], header[1]));

    private void HandleRegisterCommandRequested(GameInterfaceEvent eventData)
    {
        if (eventData.Data is not Dictionary<string, string> dataDict) return;

        var commandName = dataDict.GetValueOrDefault("name") ?? "DEFAULT";
        var description = dataDict.GetValueOrDefault("description") ?? "DEFAULT";
        var alias = dataDict.GetValueOrDefault("alias") ?? "DEFAULT";
        var permission = dataDict.GetValueOrDefault("minPermission") ?? "User";
        var targetRequired = (dataDict.GetValueOrDefault("requiresTarget") ?? "0") == "1";
        var supportedGamesStr = dataDict.GetValueOrDefault("supportedGames") ?? "";
        var eventKey = dataDict.GetValueOrDefault("eventKey") ?? commandName;

        var supportedGames = supportedGamesStr.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(g => Enum.TryParse<Reference.Game>(g.Trim(), out var game) ? game : (Reference.Game?)null)
            .Where(g => g.HasValue)
            .Select(g => g!.Value);

        var plugin = this;

        var scriptCommand = _scriptCommandFactory.CreateScriptCommand(
            commandName, alias, description, permission, targetRequired,
            [], ExecuteAction, supportedGames);

        _manager.RemoveCommandByName(scriptCommand.Name);
        _manager.AddAdditionalCommand(scriptCommand);
        _logger.LogDebug("[GameInterface] registered dynamic command {Name}", commandName);
        return;

        Task ExecuteAction(GameEvent gameEvent)
        {
            if (!plugin.ValidateEnabled(gameEvent.Owner, gameEvent.Origin)) return Task.CompletedTask;

            if (gameEvent.Data == "--reload" && gameEvent.Origin.Level == Data.Models.Client.EFClient.Permission.Owner)
            {
                plugin.QueueEventMessage(gameEvent.Owner, true, "GetCommandsRequested", null, null, null,
                    new Dictionary<string, string> { ["name"] = gameEvent.Extra?.ToString() ?? "" });
            }
            else
            {
                plugin.SendScriptCommand(gameEvent.Owner, $"{eventKey}Execute", gameEvent.Origin, gameEvent.Target,
                    new Dictionary<string, string> { ["args"] = gameEvent.Data ?? "" });
            }

            return Task.CompletedTask;
        }
    }

    private void HandleGetBusModeRequested(GameInterfaceEvent eventData, IGameServer server)
    {
        if (_state.GetServerState(server.Id) is not { } state) return;

        if (eventData.Data is not Dictionary<string, string> dataDict) return;

        var isUpToDate = dataDict.ContainsKey("version");

        if (!isUpToDate && state.IsUpToDate != false)
        {
            _logger.LogWarning(
                "[GameInterface] the scripts on {Server} are too old, so the game interface stays off there. Replace them with those from GameFiles/GameInterface, as its README.MD says",
                server.Id);
        }

        state.IsUpToDate = isUpToDate;

        // files can only be used once the script has said where they are
        state.ChooseBus(dataDict);
        _logger.LogDebug("[GameInterface] {ServerId} uses {Bus}", server.Id, state.Bus.GetType().Name);
    }

    #endregion

    #region Helpers

    private void QueueEventMessage(IGameServer server, bool responseExpected, string eventType,
        string? subType, EFClient? origin, EFClient? target, Dictionary<string, string> data)
    {
        var serverState = _state.GetServerState(server.Id);
        if (serverState is null) return;

        var output = FormatEventMessage(responseExpected, eventType, subType,
            origin?.ClientNumber ?? -1, target?.ClientNumber ?? -1, data);

        serverState.Send(output);
    }

    private void SendScriptCommand(IGameServer server, string command, EFClient? origin, EFClient? target,
        Dictionary<string, string>? data)
    {
        var serverState = _state.GetServerState(server.Id);
        if (serverState is not { Enabled: true, IsUpToDate: true }) return;

        QueueEventMessage(server, false, "ExecuteCommandRequested", command, origin, target,
            data ?? new Dictionary<string, string>());
    }

    private int CalculateDelay(IGameServer server)
    {
        var delayMs = _config.PollingRate;

        if (server.MatchEndTime is null) return delayMs;

        const int extraDelay = 15000;
        var diff = (DateTime.Now - server.MatchEndTime.Value).TotalMilliseconds;
        if (diff is < 0 or >= extraDelay) return delayMs;

        delayMs = (int)(extraDelay - diff) + _config.PollingRate;
        _logger.LogDebug("[GameInterface] increasing delay to {Delay}ms due to recent map change", delayMs);

        return delayMs;
    }

    private async Task<EFClientStatistics?> GetClientStatsAsync(int clientId, long serverId, CancellationToken token)
    {
        try
        {
            await using var context = _contextFactory.CreateContext(false);
            return await context.ClientStatistics
                .FirstOrDefaultAsync(s => s.ClientId == clientId && s.ServerId == serverId, token);
        }
        catch (Exception ex)
        {
            _logger.LogError("[GameInterface] failed to get client stats: {Exception}", ex.ToString());
            return null;
        }
    }

    private bool ValidateEnabled(IGameServer server, EFClient origin)
    {
        var problem = GameInterfaceTexts.GetProblem(_translationLookup, _state.GetServerState(server.Id));
        if (problem is not null)
            origin.Tell(problem);
        return problem is null;
    }


    #endregion

    #region Dispose

    public void Dispose()
    {
        IManagementEventSubscriptions.ClientStateInitialized -= OnClientEnteredMatch;
        IManagementEventSubscriptions.ClientMoved -= OnClientEnteredMatch;
        IGameServerEventSubscriptions.MonitoringStarted -= OnServerMonitoringStart;
        IGameServerEventSubscriptions.ServerRemoved -= OnServerRemoved;
        IGameEventSubscriptions.MatchStarted -= OnMatchStart;
        IManagementEventSubscriptions.ClientPenaltyAdministered -= OnPenalty;

        _state.StopAll();

        _logger.LogInformation("[GameInterface] Game Interface unloaded");
    }

    #endregion

    #region Message Formatting / Parsing

    internal static string FormatEventMessage(bool responseExpected, string eventType, string? subType,
        int originClientNumber, int targetClientNumber, Dictionary<string, string>? data)
    {
        // subType must never be empty — CoD GSC strtok collapses consecutive delimiters,
        // which shifts all subsequent field indices. The JS version produced the literal
        // string "null" for null values via JavaScript template interpolation.
        return $"{(responseExpected ? '1' : '0')}{GroupSeparator}{eventType}{GroupSeparator}" +
               $"{subType ?? "null"}{GroupSeparator}{originClientNumber}{GroupSeparator}" +
               $"{targetClientNumber}{GroupSeparator}{BuildDataString(data)}";
    }

    private static string BuildDataString(Dictionary<string, string>? data)
    {
        if (data is null || data.Count == 0) return "";

        var sb = new StringBuilder();
        var first = true;
        foreach (var (key, value) in data)
        {
            if (!first) sb.Append(RecordSeparator);
            sb.Append(key);
            sb.Append(UnitSeparator);
            sb.Append(value);
            first = false;
        }

        return sb.ToString();
    }

    private static GameInterfaceEvent ParseEvent(string input)
    {
        if (string.IsNullOrEmpty(input)) return new GameInterfaceEvent();

        var parts = input.Split(GroupSeparator);
        return new GameInterfaceEvent
        {
            EventType = parts.Length > 1 ? parts[1] : null,
            SubType = parts.Length > 2 ? parts[2] : null,
            ClientNumber = parts.Length > 3 ? parts[3] : null,
            Data = parts.Length > 4 ? ParseDataString(parts[4]) : null
        };
    }

    private static object? ParseDataString(string data)
    {
        if (string.IsNullOrEmpty(data)) return data;

        var dict = new Dictionary<string, string>();
        foreach (var segment in data.Split(RecordSeparator))
        {
            var kv = segment.Split(UnitSeparator);
            if (kv.Length == 2)
                dict[kv[0]] = kv[1];
        }

        return dict.Count == 0 ? data : dict;
    }

    private static List<string> ChunkString(string str, int chunkSize)
    {
        var result = new List<string>((str.Length / chunkSize) + 1);
        for (var i = 0; i < str.Length; i += chunkSize)
            result.Add(str.Substring(i, Math.Min(chunkSize, str.Length - i)));
        return result;
    }

    #endregion
}

#region Supporting Types

public class GameInterfaceState
{
    private readonly ConcurrentDictionary<string, ServerState> _servers = new();

    public ServerState? GetServerState(string serverId) =>
        _servers.TryGetValue(serverId, out var state) ? state : null;

    public void SetServerState(string serverId, ServerState state) => _servers[serverId] = state;

    public void RemoveServerState(string serverId) => _servers.TryRemove(serverId, out _);

    public void StopAll()
    {
        foreach (var state in _servers.Values)
        {
            state.Dispose();
        }
    }
}

public sealed class ServerState : IDisposable
{
    private readonly Lock _lock = new();
    private readonly MessageBus? _messages;

    public ServerState(Server server)
    {
        Server = server;
        Bus = new DvarBus(server);

        // the server's connection carries messages, but its scripts may still use dvars
        if (server.Connection is IScriptMessageConnection connection) _messages = new MessageBus(connection, () => UseBus(_messages!));
    }

    public Server Server { get; }
    public bool Enabled { get; set; }

    /// <summary>If the server's scripts tell their version, as all since 3.0 do. Null until they have loaded and answered</summary>
    public bool? IsUpToDate { get; set; }

    /// <summary>When they were last asked for it</summary>
    public DateTime AskedAt { get; set; } = DateTime.UtcNow;

    /// <summary>How data is exchanged with the server's scripts</summary>
    public ScriptBus Bus { get; private set; }

    public CancellationTokenSource? LoopCts { get; set; }
    public Task? LoopTask { get; set; }

    /// <summary>Sends something as soon as there is room for it</summary>
    /// <param name="onlyOnce">Not if the same still waits to be sent</param>
    public void Send(string message, bool onlyOnce = false)
    {
        lock (_lock)
        {
            if (!onlyOnce || !Bus.Pending.Contains(message)) Bus.Pending.Enqueue(message);
        }
    }

    /// <summary>Uses what the scripts have said they do, or dvars until they have</summary>
    public void ChooseBus(IReadOnlyDictionary<string, string>? settings) =>
        UseBus(FileBus.TryCreate(settings) ?? (ScriptBus)new DvarBus(Server));

    private void UseBus(ScriptBus bus)
    {
        lock (_lock)
        {
            // that they have sent a message says it all
            if (Bus is MessageBus) return;

            while (Bus.Pending.TryDequeue(out var message)) bus.Pending.Enqueue(message);
            Bus = bus;
        }
    }

    /// <summary>Gets rid of what is left of an earlier session, and finds out if the scripts use messages</summary>
    /// <param name="question">Only scripts that do can answer this</param>
    public async Task StartBusAsync(string question, CancellationToken token)
    {
        await Bus.ClearAsync(token);
        if (_messages is not null) await _messages.SendAsync(question, token);
    }

    public void Stop()
    {
        LoopCts?.Cancel();
        LoopCts?.Dispose();
        LoopCts = null;
    }

    public void Dispose()
    {
        Stop();
        _messages?.Dispose();
    }
}

/// <summary>A way to exchange data with the scripts of a server</summary>
public abstract class ScriptBus
{
    /// <summary>What has to be sent, in this order</summary>
    public ConcurrentQueue<string> Pending { get; } = new();

    /// <summary>How long to wait between two exchanges. Null for the interval in the settings, if it asks something of the server</summary>
    public virtual TimeSpan? Interval => null;

    public virtual bool PausesWithoutPlayers => true;

    /// <summary>The scripts of the next match may use another</summary>
    public virtual bool LastsForMatchOnly => true;

    public abstract Task ClearAsync(CancellationToken token);
    public abstract Task<IReadOnlyCollection<string>> ReceiveAsync(CancellationToken token);
    public abstract Task SendPendingAsync(CancellationToken token);
}

/// <summary>One place for each direction, which holds one message until the other side has emptied it</summary>
public abstract class MailboxBus : ScriptBus
{
    private bool _hasReceived;

    protected abstract Task<string> ReadInAsync(CancellationToken token);
    protected abstract Task WriteInAsync(string value, CancellationToken token);
    protected abstract Task WriteOutAsync(string value, CancellationToken token);

    public override Task ClearAsync(CancellationToken token) => WriteInAsync("", token);

    public override async Task<IReadOnlyCollection<string>> ReceiveAsync(CancellationToken token)
    {
        var message = await ReadInAsync(token);
        _hasReceived = !string.IsNullOrEmpty(message) && message != "null";
        if (!_hasReceived) return [];

        await ClearAsync(token);
        return [message];
    }

    public override async Task SendPendingAsync(CancellationToken token)
    {
        // one thing at a time, and what the game has to say goes first
        if (!_hasReceived && Pending.TryDequeue(out var message)) await WriteOutAsync(message, token);
    }
}

public sealed class DvarBus(Server server) : MailboxBus
{
    private const string InDvar = "sv_iw4madmin_in";
    private const string OutDvar = "sv_iw4madmin_out";

    protected override async Task<string> ReadInAsync(CancellationToken token) =>
        (await server.GetDvarAsync(InDvar, "", token))?.Value ?? "";

    protected override Task WriteInAsync(string value, CancellationToken token) =>
        server.SetDvarAsync(InDvar, value, token);

    // goes through the console, where a quote would end the value
    protected override Task WriteOutAsync(string value, CancellationToken token) =>
        server.SetDvarAsync(OutDvar,
            value.Replace("\"", server.RconParser.Configuration.EscapedQuote, StringComparison.Ordinal), token);
}

public sealed class FileBus(string inFile, string outFile) : MailboxBus
{
    /// <returns>null if the scripts do not use files</returns>
    public static FileBus? TryCreate(IReadOnlyDictionary<string, string>? settings)
    {
        if (settings?.GetValueOrDefault("mode") != "file"
            || !settings.TryGetValue("directory", out var directory)
            || !settings.TryGetValue("inLocation", out var inFile)
            || !settings.TryGetValue("outLocation", out var outFile))
        {
            return null;
        }

        directory = directory.Replace("'", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal);
        return new FileBus(Path.Combine(directory, inFile), Path.Combine(directory, outFile));
    }

    protected override Task<string> ReadInAsync(CancellationToken token) => File.ReadAllTextAsync(inFile, token);

    protected override Task WriteInAsync(string value, CancellationToken token) =>
        File.WriteAllTextAsync(inFile, value, token);

    protected override Task WriteOutAsync(string value, CancellationToken token) =>
        File.WriteAllTextAsync(outFile, value, token);
}

/// <summary>Messages over the server's connection, which come by themselves and wait in line</summary>
public sealed class MessageBus : ScriptBus, IDisposable
{
    private const string Channel = "iw4madmin";

    private readonly ConcurrentQueue<string> _received = new();
    private readonly IScriptMessageConnection _connection;
    private readonly Action _onUsed;

    /// <param name="onUsed">Called when the scripts send something</param>
    public MessageBus(IScriptMessageConnection connection, Action onUsed)
    {
        _connection = connection;
        _onUsed = onUsed;
        _connection.ScriptMessageReceived += OnReceived;
    }

    public override TimeSpan? Interval => TimeSpan.FromMilliseconds(50);
    public override bool PausesWithoutPlayers => false;
    public override bool LastsForMatchOnly => false;

    private void OnReceived(string channel, string message)
    {
        if (channel != Channel) return;
        _received.Enqueue(message);
        _onUsed();
    }

    public Task SendAsync(string message, CancellationToken token) =>
        _connection.SendScriptMessageAsync(Channel, message, token);

    public override Task ClearAsync(CancellationToken token) => Task.CompletedTask;

    public override Task<IReadOnlyCollection<string>> ReceiveAsync(CancellationToken token)
    {
        var messages = new List<string>();
        while (_received.TryDequeue(out var message)) messages.Add(message);
        return Task.FromResult<IReadOnlyCollection<string>>(messages);
    }

    public override async Task SendPendingAsync(CancellationToken token)
    {
        while (Pending.TryDequeue(out var message)) await SendAsync(message, token);
    }

    public void Dispose() => _connection.ScriptMessageReceived -= OnReceived;
}

public class GameInterfaceEvent
{
    public string? EventType { get; init; }
    public string? SubType { get; init; }
    public string? ClientNumber { get; init; }
    public object? Data { get; init; }
}

public class GameInterfaceConfig
{
    public int PollingRate { get; set; } = 300;
}

#endregion

#region Commands

/// <summary>English for texts that the translations do not have yet</summary>
internal static class GameInterfaceTexts
{
    public static string Get(ITranslationLookup lookup, string key, string english) =>
        lookup[key] is { Length: > 0 } text && text != key ? text : english;

    /// <summary>Why nothing can be asked of a server's scripts, or null if it can</summary>
    public static string? GetProblem(ITranslationLookup lookup, ServerState? server) => server switch
    {
        { Enabled: true, IsUpToDate: true } => null,
        { Enabled: true, IsUpToDate: false } => Get(lookup, "PLUGINS_GAMEINTERFACE_OUTDATED",
            "The game interface scripts on this server are too old and need to be updated"),
        { Enabled: true } => Get(lookup, "PLUGINS_GAMEINTERFACE_NOT_READY",
            "The game interface scripts on this server have not answered yet. If they never do, they need to be updated"),
        _ => Get(lookup, "PLUGINS_GAMEINTERFACE_NOT_ENABLED", "Game interface is not enabled on this server")
    };
}

/// <summary>Which games have what a command needs</summary>
public static class ScriptGames
{
    public static readonly Game[] All =
        [Game.IW1, Game.UO, Game.IW2, Game.IW3, Game.IW4, Game.IW5, Game.IW6, Game.T4, Game.T5, Game.T6, Game.T7];

    // the oldest games have nothing to make a player faster
    public static readonly Game[] Speed =
        [Game.IW3, Game.IW4, Game.IW5, Game.IW6, Game.T4, Game.T5, Game.T6, Game.T7];

    public static readonly Game[] Perks = [Game.IW3, Game.IW4, Game.IW5, Game.T4, Game.T5, Game.T6, Game.T7];
    public static readonly Game[] Killstreaks = [Game.IW3, Game.IW4, Game.IW5, Game.T4, Game.T5, Game.T6, Game.T7];
    public static readonly Game[] Visions = [Game.IW4, Game.IW5];
    public static readonly Game[] Zombies = [Game.T4, Game.T5, Game.T6, Game.T7];
}

/// <summary>Who a command is used on</summary>
public enum CommandTarget
{
    Nobody,
    Player,

    /// <summary>Whoever uses it, if they name nobody</summary>
    SelfOrPlayer
}

/// <summary>A command that a game's scripts carry out. They answer the player themselves</summary>
public abstract class GameInterfaceCommand : Command
{
    private readonly GameInterfaceState _state;

    /// <param name="description">In English, for when there is no translation</param>
    protected GameInterfaceCommand(CommandConfiguration config, ITranslationLookup translationLookup,
        GameInterfaceState state, string name, string alias, string description,
        Data.Models.Client.EFClient.Permission permission, Game[] games, CommandTarget target, params CommandArgument[] arguments) : base(config, translationLookup)
    {
        _state = state;
        Name = name;
        Alias = alias;
        Category = CommandCategories.Fun;
        Description = Text($"COMMANDS_{name.ToUpperInvariant()}_DESC", description);
        Permission = permission;
        SupportedGames = games;
        RequiresTarget = target != CommandTarget.Nobody;
        TargetsSelfByDefault = target == CommandTarget.SelfOrPlayer;
        Arguments = RequiresTarget
            ? [Player(translationLookup, required: !TargetsSelfByDefault), .. arguments]
            : arguments;
    }

    /// <summary>What the scripts know the command as</summary>
    protected abstract string ScriptCommand { get; }

    /// <summary>What the scripts are told to do, and to whom</summary>
    protected virtual (string ScriptCommand, EFClient? Target) GetOrder(GameEvent gameEvent) =>
        (ScriptCommand, RequiresTarget ? gameEvent.Target : null);

    /// <summary>What goes with it. Nothing is sent if this is null, and the player has been told why</summary>
    protected virtual Dictionary<string, string>? GetData(GameEvent gameEvent) => [];

    public override Task ExecuteAsync(GameEvent gameEvent)
    {
        ArgumentNullException.ThrowIfNull(gameEvent);

        var serverState = _state.GetServerState(gameEvent.Owner.Id);

        if (GameInterfaceTexts.GetProblem(_translationLookup, serverState) is { } problem)
        {
            gameEvent.Origin.Tell(problem);
            return Task.CompletedTask;
        }

        var (scriptCommand, target) = GetOrder(gameEvent);
        var targetSlot = SlotOf(target, gameEvent.Owner);

        // it must not fall back to whoever used it
        if (target is not null && targetSlot < 0)
        {
            gameEvent.Origin.Tell(_translationLookup["COMMAND_TARGET_NOTFOUND"]);
            return Task.CompletedTask;
        }

        if (GetData(gameEvent) is { } data)
        {
            serverState!.Send(GameInterfacePlugin.FormatEventMessage(false, "ExecuteCommandRequested", scriptCommand,
                SlotOf(gameEvent.Origin, gameEvent.Owner), targetSlot, data));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The slot of a client on a server, or -1 if they are not on it. Commands also come from the web front and from other
    /// servers, and the slot such a client has there would be somebody else's here
    /// </summary>
    private static int SlotOf(EFClient? client, Server server) => client is null
        ? -1
        : server.Clients.FirstOrDefault(other => other?.NetworkId == client.NetworkId)?.ClientNumber ?? -1;

    /// <summary>The number given to the command. Null if it is none or out of range, and the player has been told how to use it</summary>
    protected int? ReadNumber(GameEvent gameEvent, string? text, int least, int most)
    {
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            && number >= least && number <= most)
        {
            return number;
        }

        gameEvent.Origin.Tell(Syntax);
        return null;
    }

    private string Text(string key, string english) =>
        GameInterfaceTexts.Get(_translationLookup, $"PLUGINS_GAMEINTERFACE_{key}", english);

    /// <param name="name">In English, for when there is no translation</param>
    protected static CommandArgument Argument(ITranslationLookup lookup, string key, string name, bool required = true) =>
        new() { Name = GameInterfaceTexts.Get(lookup, $"PLUGINS_GAMEINTERFACE_ARGS_{key}", name), Required = required };

    protected static CommandArgument Player(ITranslationLookup lookup, bool required = true) =>
        new() { Name = GameInterfaceTexts.Get(lookup, "COMMANDS_ARGS_PLAYER", "player"), Required = required };

    /// <summary>One that has to be written as it is shown</summary>
    protected static CommandArgument Literal(string name) => new() { Name = name, Required = true };
}

public class GiveWeaponCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "giveweapon", "gw", "gives yourself or a player a weapon",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer, Argument(translationLookup, "WEAPON", "weapon name"))
{
    protected override string ScriptCommand => "GiveWeapon";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["weaponName"] = gameEvent.Data };
}

public class TakeWeaponsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "takeweapons", "tw", "takes all weapons from yourself or a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "TakeWeapons";
}

public class GiveAmmoCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "ammo", "am", "refills the ammo of yourself or a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "GiveAmmo";
}

public class HealCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "heal", "hl", "gives yourself or a player full health",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "Heal";
}

public class GodCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "god", "gm", "switches god mode on or off for yourself or a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "God";
}

public class SwitchTeamCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "switchteam", "st", "switches yourself or a player to the opposite team",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    public override string Category => CommandCategories.Players;
    protected override string ScriptCommand => "SwitchTeams";
}

public class BalanceTeamsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "balance", "bal", "moves players until the teams are balanced",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.Nobody)
{
    public override string Category => CommandCategories.Server;
    protected override string ScriptCommand => "BalanceTeams";
}

public class LockControlsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "lockcontrols", "lc", "locks target player's controls",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.Player)
{
    protected override string ScriptCommand => "LockControls";
}

public class FreezeAllCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "freeze", "fz", "locks or unlocks the controls of a player, or of everybody but yourself",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "FreezeAll";

    // without a name it is for everybody else, and people can name themselves
    protected override (string ScriptCommand, EFClient? Target) GetOrder(GameEvent gameEvent) =>
        gameEvent.Message.Trim().Contains(' ') ? ("LockControls", gameEvent.Target) : (ScriptCommand, null);
}

public class SlapCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "slap", "slp", "throws a player into the air, with damage if you want",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.Player, Argument(translationLookup, "DAMAGE", "damage", required: false))
{
    protected override string ScriptCommand => "Slap";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent)
    {
        if (string.IsNullOrWhiteSpace(gameEvent.Data)) return [];

        return ReadNumber(gameEvent, gameEvent.Data, 0, 1000) is { } damage
            ? new() { ["damage"] = damage.ToString(CultureInfo.InvariantCulture) }
            : null;
    }
}

public class SetSpeedCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "speed", "spd", "sets how fast you or a player are in percent, 100 is normal",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.Speed, CommandTarget.SelfOrPlayer, Argument(translationLookup, "PERCENT", "percent"))
{
    protected override string ScriptCommand => "SetSpeed";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        ReadNumber(gameEvent, gameEvent.Data, 10, 500) is { } number
            ? new() { ["percent"] = number.ToString(CultureInfo.InvariantCulture) }
            : null;
}

public class NoClipCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "noclip", "nc", "switches noclip on or off for yourself or a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "NoClip";
}

public class HideCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "hide", "hi", "hides or shows yourself or a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "Hide";
}

public class AlertCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "alert", "alr", "alert a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.Player, new CommandArgument { Name = GameInterfaceTexts.Get(translationLookup, "COMMANDS_ARGS_MESSAGE", "message"), Required = true })
{
    protected override string ScriptCommand => "Alert";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["alertType"] = "Alert", ["message"] = gameEvent.Data };
}

public class WhereCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "where", "wh", "shows the position of yourself or a player, as goto takes it",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "Where";
}

public class GotoPlayerCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "gotoplayer", "g2p", "teleport to a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.Player)
{
    protected override string ScriptCommand => "Goto";
}

public class PlayerToMeCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "playertome", "p2m", "teleport a player to you",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.Player)
{
    protected override string ScriptCommand => "PlayerToMe";
}

public class GotoCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "goto", "g2", "teleport to a position",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.Nobody, Literal("x"), Literal("y"), Literal("z"))
{
    protected override string ScriptCommand => "Goto";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent)
    {
        var args = (gameEvent.Data ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var data = new Dictionary<string, string>();

        foreach (var (axis, text) in new[] { "x", "y", "z" }.Zip(args))
        {
            if (ReadNumber(gameEvent, text, -200000, 200000) is not { } number) return null;
            data[axis] = number.ToString(CultureInfo.InvariantCulture);
        }

        return data;
    }
}

public class ReturnCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "return", "ret", "teleports yourself or a player back to before the last teleport",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    protected override string ScriptCommand => "Return";
}

public class KillPlayerCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "kill", "kpl", "kill a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.All, CommandTarget.Player)
{
    protected override string ScriptCommand => "Kill";
}

public class SetSpectatorCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "setspectator", "spec", "makes yourself or a player a spectator",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.SelfOrPlayer)
{
    public override string Category => CommandCategories.Players;
    protected override string ScriptCommand => "SetSpectator";
}

public class SpectateCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "spectate", "spt", "makes you a spectator who watches a player",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.Player)
{
    public override string Category => CommandCategories.Players;
    protected override string ScriptCommand => "Spectate";
}

public class EndRoundCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "endround", "er", "ends the round as if its time was up",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.All, CommandTarget.Nobody)
{
    public override string Category => CommandCategories.Server;
    protected override string ScriptCommand => "EndRound";
}

public class GiveKillstreakCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "killstreak", "gks", "gives yourself or a player a killstreak",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, ScriptGames.Killstreaks, CommandTarget.SelfOrPlayer, Argument(translationLookup, "KILLSTREAK", "killstreak name"))
{
    protected override string ScriptCommand => "GiveKillstreak";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["killstreak"] = gameEvent.Data };
}

public class SetVisionCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "vision", "vis", "switches the view of yourself or a player to thermal, night or off",
        Data.Models.Client.EFClient.Permission.Administrator, ScriptGames.Visions, CommandTarget.SelfOrPlayer, Literal("thermal|night|off"))
{
    protected override string ScriptCommand => "SetVision";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent)
    {
        var vision = (gameEvent.Data ?? "").Trim().ToLowerInvariant();
        if (vision is "thermal" or "night" or "off") return new() { ["vision"] = vision };

        gameEvent.Origin.Tell(Syntax);
        return null;
    }
}

// These change what a match counts, which is up to the owner
public class GivePerkCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "perk", "gpk", "gives yourself or a player a perk",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Perks, CommandTarget.SelfOrPlayer, Argument(translationLookup, "PERK", "perk name"))
{
    protected override string ScriptCommand => "GivePerk";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["perk"] = gameEvent.Data };
}

public class GivePointsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "points", "pts", "gives yourself or a player points in zombies, or takes them if below 0",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Zombies, CommandTarget.SelfOrPlayer, Argument(translationLookup, "POINTS", "points"))
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "GivePoints";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        ReadNumber(gameEvent, gameEvent.Data, -10000000, 10000000) is { } number
            ? new() { ["points"] = number.ToString(CultureInfo.InvariantCulture) }
            : null;
}

public class SpawnPowerupCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "powerup", "pup", "drops a powerup at yourself or a player in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Zombies, CommandTarget.SelfOrPlayer, Argument(translationLookup, "POWERUP", "powerup name"))
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "SpawnPowerup";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["powerup"] = gameEvent.Data };
}

public class ReviveCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "revive", "rv", "revives yourself or a player in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Zombies, CommandTarget.SelfOrPlayer)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "Revive";
}

public class RespawnCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "respawn", "rsp", "brings back yourself or a player who is out until the next round in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Zombies, CommandTarget.SelfOrPlayer)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "Respawn";
}

public class TurnOnPowerCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "power", "pwr", "turns on the power in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Zombies, CommandTarget.Nobody)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "TurnOnPower";
}

public class OpenDoorsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "opendoors", "od", "opens all doors in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Zombies, CommandTarget.Nobody)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "OpenDoors";
}

public class SetRoundCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "round", "rnd", "goes to a round in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ScriptGames.Zombies, CommandTarget.Nobody, Argument(translationLookup, "ROUND", "round"))
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "SetRound";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        ReadNumber(gameEvent, gameEvent.Data, 1, 255) is { } number
            ? new() { ["round"] = number.ToString(CultureInfo.InvariantCulture) }
            : null;
}

#endregion
