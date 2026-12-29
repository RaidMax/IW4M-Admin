#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.3.22.1-preview

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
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

    private const string InDvar = "sv_iw4madmin_in";
    private const string OutDvar = "sv_iw4madmin_out";
    private const string MessageChannel = "iw4madmin";
    private const string IntegrationEnabledDvar = "sv_iw4madmin_integration_enabled";
    private const char GroupSeparator = '\x1d';
    private const char RecordSeparator = '\x1e';
    private const char UnitSeparator = '\x1f';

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
            serverState.Stop();
            serverState.StopListening();
            _state.RemoveServerState(serverId);
        }

        return Task.CompletedTask;
    }

    private Task OnMatchStart(MatchStartEvent matchStartEvent, CancellationToken token)
    {
        // the scripts on the next map use them as well
        if (_state.GetServerState(matchStartEvent.Server.Id) is not { UsesMessages: false } state) return Task.CompletedTask;

        state.BusMode = "rcon";

        // with nobody on, nothing is sent, and one is enough for all the maps until somebody comes
        var request = FormatEventMessage(true, "GetBusModeRequested", null, -1, -1, []);
        if (!state.CommandQueue.Contains(request)) state.CommandQueue.Enqueue(request);
        return Task.CompletedTask;
    }

    #endregion

    #region Server Loop

    private void InitializeServer(Server server)
    {
        _state.GetServerState(server.Id)?.StopListening();
        var state = new ServerState(server);
        _state.SetServerState(server.Id, state);
        state.Listen(MessageChannel);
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

            // Clear any stale dvar state from a previous session
            await SetDvarValueAsync(server, InDvar, "", token);

            // Only scripts that use messages answer this. Until one does, it is dvars or files
            if (state.Messages is not null)
            {
                await state.Messages.SendScriptMessageAsync(MessageChannel,
                    FormatEventMessage(true, "GetBusModeRequested", null, -1, -1, null), token);
            }

            // Request bus mode and available commands from the game
            QueueEventMessage(server, true, "GetBusModeRequested", null, null, null,
                new Dictionary<string, string>());
            QueueEventMessage(server, true, "GetCommandsRequested", null, null, null,
                new Dictionary<string, string>());

            // Phase 2: Main polling loop
            while (!token.IsCancellationRequested)
            {
                if (!state.IncomingMessages.IsEmpty || state.UsesMessages)
                {
                    await ExchangeMessagesAsync(server, state, token);
                    await Task.Delay(MessageInterval, token);
                    continue;
                }

                await Task.Delay(CalculateDelay(server), token);

                if (server.ConnectedClients.Count == 0 && !Utilities.IsDevelopment)
                {
                    _logger.LogDebug("[GameInterface] no clients connected, pausing loop for {ServerId}", server.Id);
                    return; // loop exits; OnClientEnteredMatch will restart it
                }

                await PollServerAsync(server, state, token);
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

    // nothing is asked of the server for this
    private static readonly TimeSpan MessageInterval = TimeSpan.FromMilliseconds(50);

    private async Task ExchangeMessagesAsync(Server server, ServerState state, CancellationToken token)
    {
        try
        {
            while (state.IncomingMessages.TryDequeue(out var input))
            {
                _logger.LogDebug("[GameInterface] received message from {ServerId}: {Input}", server.Id, input);
                state.UsesMessages = true;
                await ProcessEventMessageAsync(input, server, token);
            }

            while (state.UsesMessages && state.CommandQueue.TryDequeue(out var outgoing))
            {
                await state.Messages!.SendScriptMessageAsync(MessageChannel, outgoing, token);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[GameInterface] messages could not be exchanged with {ServerId}: {Exception}",
                server.Id, ex.ToString());
        }
    }

    private async Task PollServerAsync(Server server, ServerState state, CancellationToken token)
    {
        try
        {
            var input = await GetDvarValueAsync(server, InDvar, token);

            if (string.IsNullOrEmpty(input) || input == "null")
            {
                // No data from game — send next outgoing message if queued
                if (!state.CommandQueue.TryDequeue(out var outgoing)) return;
                _logger.LogDebug("[GameInterface] sending queued command to {ServerId}", server.Id);
                await SetDvarValueAsync(server, OutDvar, outgoing, token);

                return;
            }

            _logger.LogDebug("[GameInterface] received data from {ServerId}: {Input}", server.Id, input);

            // Acknowledge receipt by clearing the inbound dvar
            await SetDvarValueAsync(server, InDvar, "", token);

            // Process the message from the game
            await ProcessEventMessageAsync(input, server, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        } // let the outer loop handle cancellation
        catch (Exception ex)
        {
            _logger.LogWarning("[GameInterface] poll iteration failed for {ServerId}: {Exception}",
                server.Id, ex.ToString());
        }
    }

    /// <summary>
    /// Reads a dvar value, using file bus or direct RCon depending on current bus mode.
    /// </summary>
    private async Task<string> GetDvarValueAsync(Server server, string dvarName, CancellationToken token)
    {
        if (_state.GetServerState(server.Id) is { BusMode: "file" } state)
        {
            var path = Path.Combine(state.BusDir, state.FileFor(dvarName == InDvar));
            return await File.ReadAllTextAsync(path, token);
        }

        var dvar = await server.GetDvarAsync(dvarName, "", token);
        return dvar?.Value ?? "";
    }

    /// <summary>
    /// Writes a dvar value, using file bus or direct RCon depending on current bus mode.
    /// </summary>
    private async Task SetDvarValueAsync(Server server, string dvarName, string value, CancellationToken token)
    {
        if (_state.GetServerState(server.Id) is { BusMode: "file" } state)
        {
            var path = Path.Combine(state.BusDir, state.FileFor(dvarName == InDvar));
            _logger.LogDebug("[GameInterface] writing {Value} to {File}", value, path);
            await File.WriteAllTextAsync(path, value, token);
            return;
        }

        await server.SetDvarAsync(dvarName, value, token);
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

            // a message arrives as it is, but a dvar goes through the console
            var quoteReplace = _state.GetServerState(server.Id) is { UsesMessages: true } ? "\""
                : server.GameCode == Reference.Game.T6 ? "\\\\\\\"" : "\\\"";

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
                        ["response"] = chunks[i].Replace("\"", quoteReplace, StringComparison.Ordinal)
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

    // Scripts send "name:value,name:value," and a value can have both signs as well
    internal static IEnumerable<(string Name, string Value)> ParseHeaders(string headers) =>
        Regex.Matches(headers, @"(?:^|,)\s*(?<name>[A-Za-z0-9-]+)\s*:(?<value>.*?)(?=,\s*[A-Za-z0-9-]+\s*:|,?\s*$)")
            .Select(match => (match.Groups["name"].Value, match.Groups["value"].Value.Trim()));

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
        // that it came as a message says it all, and the other servers may use something else
        if (_state.GetServerState(server.Id) is not { UsesMessages: false } state) return;

        if (eventData.Data is not Dictionary<string, string> dataDict) return;

        if (state.HasFormerScripts != !dataDict.ContainsKey("version"))
        {
            state.HasFormerScripts = !state.HasFormerScripts;

            if (state.HasFormerScripts)
            {
                _logger.LogWarning(
                    "[GameInterface] the scripts on {Server} are older than this plugin, so they lack the newer commands. Update them from GameFiles/GameInterface",
                    server.Id);
            }
        }

        if (!dataDict.TryGetValue("directory", out var directory) || !dataDict.TryGetValue("mode", out var mode))
            return;

        state.BusDir = directory.Replace("'", "", StringComparison.Ordinal)
            .Replace("\"", "", StringComparison.Ordinal);

        if (mode == "file"
            && dataDict.TryGetValue("inLocation", out var inLoc)
            && dataDict.TryGetValue("outLocation", out var outLoc))
        {
            state.BusFileIn = inLoc;
            state.BusFileOut = outLoc;
        }

        state.BusMode = mode;
        _logger.LogDebug("[GameInterface] setting bus mode of {ServerId} to {Mode} dir={Dir}", server.Id, mode, state.BusDir);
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

        serverState.CommandQueue.Enqueue(output);
    }

    private void SendScriptCommand(IGameServer server, string command, EFClient? origin, EFClient? target,
        Dictionary<string, string>? data)
    {
        var serverState = _state.GetServerState(server.Id);
        if (serverState is not { Enabled: true }) return;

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
        var enabled = _state.GetServerState(server.Id) is { Enabled: true };
        if (!enabled)
            origin.Tell(Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_GAMEINTERFACE_NOT_ENABLED"]);
        return enabled;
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
            state.Stop();
            state.StopListening();
        }
    }
}

public class ServerState(Server server)
{
    public Server Server { get; } = server;
    public bool Enabled { get; set; }

    // How the server's scripts exchange data, if not by messages
    public string BusMode { get; set; } = "rcon";

    /// <summary>Set if the server's scripts are from before they told their version</summary>
    public bool HasFormerScripts { get; set; }

    public string BusDir { get; set; } = "";
    public string BusFileIn { get; set; } = "";
    public string BusFileOut { get; set; } = "";
    public string FileFor(bool isInbound) => isInbound ? BusFileIn : BusFileOut;

    public ConcurrentQueue<string> CommandQueue { get; } = new();
    public CancellationTokenSource? LoopCts { get; set; }
    public Task? LoopTask { get; set; }

    /// <summary>Set if the server's connection carries messages. Its scripts may still use dvars</summary>
    public IScriptMessageConnection? Messages { get; } = server.Connection as IScriptMessageConnection;

    public ConcurrentQueue<string> IncomingMessages { get; } = new();
    public bool UsesMessages { get; set; }

    private Action<string, string>? _listener;

    public void Listen(string onChannel)
    {
        if (Messages is null) return;

        _listener = (channel, text) =>
        {
            if (channel == onChannel) IncomingMessages.Enqueue(text);
        };
        Messages.ScriptMessageReceived += _listener;
    }

    public void StopListening()
    {
        if (Messages is not null) Messages.ScriptMessageReceived -= _listener;
    }

    public void Stop()
    {
        LoopCts?.Cancel();
        LoopCts?.Dispose();
        LoopCts = null;
    }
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

/// <summary>A command that a game's scripts carry out. They answer the player themselves</summary>
public abstract class GameInterfaceCommand : Command
{
    private readonly GameInterfaceState _state;

    protected GameInterfaceCommand(CommandConfiguration config, ITranslationLookup translationLookup,
        GameInterfaceState state, string name, string alias, string description,
        Data.Models.Client.EFClient.Permission permission, Game[]? games = null, bool requiresTarget = false,
        params CommandArgument[] arguments) : base(config, translationLookup)
    {
        _state = state;
        ForgetFormerGames(config);
        Name = name;
        Alias = alias;
        Category = CommandCategories.Fun;
        Description = description;
        Permission = permission;
        SupportedGames = games ?? AllScriptGames;
        RequiresTarget = requiresTarget;
        Arguments = requiresTarget ? [Required("player"), .. arguments] : arguments;
    }

    // What a command supported when it was first used stays in the settings. That is only for the owner to
    // decide if they changed it, and not if it is the list of an earlier version
    private static readonly Game[][] FormerGames =
    [
        [Game.IW4, Game.IW5], [Game.IW4, Game.IW5, Game.T5, Game.T6], [Game.IW4, Game.IW5, Game.T4, Game.T5, Game.T6]
    ];

    private void ForgetFormerGames(CommandConfiguration? config)
    {
        if (config?.Commands is null || !config.Commands.TryGetValue(GetType().Name, out var saved)) return;

        if (FormerGames.Any(games => games.ToHashSet().SetEquals(saved.SupportedGames ?? [])))
        {
            saved.SupportedGames = [];
        }
    }

    // all that the scripts could do before they told their version
    private static readonly HashSet<string> FormerScriptCommands =
    [
        "GiveWeapon", "TakeWeapons", "SwitchTeams", "Hide", "Alert", "Goto", "Kill", "SetSpectator", "LockControls",
        "PlayerToMe", "NoClip"
    ];

    /// <summary>What the scripts know the command as</summary>
    protected abstract string ScriptCommand { get; }

    /// <summary>What goes with it. Nothing is sent if this is null, and the player has been told why</summary>
    protected virtual Dictionary<string, string>? GetData(GameEvent gameEvent) => [];

    /// <summary>Who it is used on, if anybody. False if the player has been told that there is no such player</summary>
    protected virtual bool TryGetTarget(GameEvent gameEvent, out EFClient? target)
    {
        target = gameEvent.Target;
        return true;
    }

    public override Task ExecuteAsync(GameEvent gameEvent)
    {
        ArgumentNullException.ThrowIfNull(gameEvent);

        if (_state.GetServerState(gameEvent.Owner.Id) is not { Enabled: true } serverState)
        {
            gameEvent.Origin.Tell(Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_GAMEINTERFACE_NOT_ENABLED"]);
            return Task.CompletedTask;
        }

        // those ignore what they do not know, so nobody would get an answer
        if (serverState.HasFormerScripts && !FormerScriptCommands.Contains(ScriptCommand))
        {
            const string outdated = "PLUGINS_GAMEINTERFACE_OUTDATED";
            var text = Utilities.CurrentLocalization.LocalizationIndex[outdated];
            gameEvent.Origin.Tell(text == outdated
                ? "The game interface scripts on this server are too old for this command and need to be updated"
                : text);
            return Task.CompletedTask;
        }

        if (TryGetTarget(gameEvent, out var target) && GetData(gameEvent) is { } data)
        {
            serverState.CommandQueue.Enqueue(GameInterfacePlugin.FormatEventMessage(false, "ExecuteCommandRequested",
                ScriptCommand, NumberOn(gameEvent, gameEvent.Origin), NumberOn(gameEvent, target), data));
        }

        return Task.CompletedTask;
    }

    // Somebody on another server, or on the web front, has no number here, and theirs may be someone else's
    private static int NumberOn(GameEvent gameEvent, EFClient? client) =>
        client is not null && gameEvent.Owner.Clients.Contains(client) ? client.ClientNumber : -1;

    /// <summary>The player named in the command, or whoever used it if none is</summary>
    protected EFClient? GetOptionalTarget(GameEvent gameEvent)
    {
        var name = gameEvent.Data?.Trim().Trim('"') ?? "";

        if (name.Length == 0) return gameEvent.Origin;

        if (name.Length < 3 && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                            && number < gameEvent.Owner.Clients.Count && gameEvent.Owner.Clients[number] is { } inSlot)
        {
            return inSlot;
        }

        var found = gameEvent.Owner.GetClientByName(name);
        if (found.Count == 1) return found[0];

        gameEvent.Origin.Tell(_translationLookup[found.Count == 0 ? "COMMAND_TARGET_NOTFOUND" : "COMMAND_TARGET_MULTI"]);
        return null;
    }

    /// <summary>A number from the command, or null after telling how to use it</summary>
    protected int? GetNumber(GameEvent gameEvent, string? text, int least, int most)
    {
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            && number >= least && number <= most)
        {
            return number;
        }

        gameEvent.Origin.Tell(Syntax);
        return null;
    }

    protected static CommandArgument Required(string name) => new() { Name = name, Required = true };
    protected static CommandArgument Optional(string name) => new() { Name = name, Required = false };

    protected static readonly Game[] AllScriptGames =
        [Game.IW1, Game.UO, Game.IW2, Game.IW3, Game.IW4, Game.IW5, Game.IW6, Game.T4, Game.T5, Game.T6, Game.T7];

    // the oldest games have nothing to make a player faster
    protected static readonly Game[] SpeedGames =
        [Game.IW3, Game.IW4, Game.IW5, Game.IW6, Game.T4, Game.T5, Game.T6, Game.T7];

    protected static readonly Game[] PerkGames = [Game.IW3, Game.IW4, Game.IW5, Game.T4, Game.T5, Game.T6, Game.T7];
    protected static readonly Game[] KillstreakGames = [Game.IW3, Game.IW4, Game.IW5, Game.T4, Game.T5, Game.T6, Game.T7];
    protected static readonly Game[] VisionGames = [Game.IW4, Game.IW5];
    protected static readonly Game[] ZombiesGames = [Game.T4, Game.T5, Game.T6, Game.T7];
}

/// <summary>Without a name, it is for whoever uses it</summary>
public abstract class SelfOrPlayerCommand(CommandConfiguration config, ITranslationLookup translationLookup,
    GameInterfaceState state, string name, string alias, string description, Data.Models.Client.EFClient.Permission permission)
    : GameInterfaceCommand(config, translationLookup, state, name, alias, description, permission,
        arguments: Optional("player"))
{
    protected override bool TryGetTarget(GameEvent gameEvent, out EFClient? target)
    {
        target = GetOptionalTarget(gameEvent);
        return target is not null;
    }
}

public class GiveWeaponCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "giveweapon", "gw", "gives specified weapon",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, AllScriptGames, true, Required("weapon name"))
{
    protected override string ScriptCommand => "GiveWeapon";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["weaponName"] = gameEvent.Data };
}

public class TakeWeaponsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "takeweapons", "tw", "take all weapons from specified player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, AllScriptGames, true)
{
    protected override string ScriptCommand => "TakeWeapons";
}

public class GiveAmmoCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : SelfOrPlayerCommand(config, translationLookup, state, "ammo", "am", "refills the ammo of yourself or a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin)
{
    protected override string ScriptCommand => "GiveAmmo";
}

public class HealCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : SelfOrPlayerCommand(config, translationLookup, state, "heal", "hl", "gives yourself or a player full health",
        Data.Models.Client.EFClient.Permission.SeniorAdmin)
{
    protected override string ScriptCommand => "Heal";
}

public class GodCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : SelfOrPlayerCommand(config, translationLookup, state, "god", "gm", "switches god mode on or off for yourself or a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin)
{
    protected override string ScriptCommand => "God";
}

public class SwitchTeamCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "switchteam", "st", "switches specified player to the opposite team",
        Data.Models.Client.EFClient.Permission.Administrator, AllScriptGames, true)
{
    public override string Category => CommandCategories.Players;
    protected override string ScriptCommand => "SwitchTeams";
}

public class BalanceTeamsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "balance", "bal", "moves players until the teams are balanced",
        Data.Models.Client.EFClient.Permission.Administrator)
{
    public override string Category => CommandCategories.Server;
    protected override string ScriptCommand => "BalanceTeams";
}

public class LockControlsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "lockcontrols", "lc", "locks target player's controls",
        Data.Models.Client.EFClient.Permission.Administrator, AllScriptGames, true)
{
    protected override string ScriptCommand => "LockControls";
}

public class FreezeAllCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "freeze", "fz", "locks or unlocks the controls of everybody but yourself",
        Data.Models.Client.EFClient.Permission.SeniorAdmin)
{
    protected override string ScriptCommand => "FreezeAll";
}

public class SlapCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "slap", "slp", "throws a player into the air, with damage if you want",
        Data.Models.Client.EFClient.Permission.Administrator, AllScriptGames, true, Optional("damage"))
{
    protected override string ScriptCommand => "Slap";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent)
    {
        if (string.IsNullOrWhiteSpace(gameEvent.Data)) return [];

        return GetNumber(gameEvent, gameEvent.Data, 0, 1000) is { } damage
            ? new() { ["damage"] = damage.ToString(CultureInfo.InvariantCulture) }
            : null;
    }
}

public class SetSpeedCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "speed", "spd", "sets how fast a player is in percent, 100 is normal",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, SpeedGames, true, Required("percent"))
{
    protected override string ScriptCommand => "SetSpeed";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        GetNumber(gameEvent, gameEvent.Data, 10, 500) is { } number
            ? new() { ["percent"] = number.ToString(CultureInfo.InvariantCulture) }
            : null;
}

public class NoClipCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "noclip", "nc", "enable noclip on yourself ingame",
        Data.Models.Client.EFClient.Permission.SeniorAdmin)
{
    protected override string ScriptCommand => "NoClip";
}

public class HideCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "hide", "hi", "hide yourself ingame",
        Data.Models.Client.EFClient.Permission.SeniorAdmin)
{
    protected override string ScriptCommand => "Hide";
}

public class AlertCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "alert", "alr", "alert a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, AllScriptGames, true, Required("message"))
{
    protected override string ScriptCommand => "Alert";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["alertType"] = "Alert", ["message"] = gameEvent.Data };
}

public class WhereCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : SelfOrPlayerCommand(config, translationLookup, state, "where", "wh", "shows the position of yourself or a player, as goto takes it",
        Data.Models.Client.EFClient.Permission.Administrator)
{
    protected override string ScriptCommand => "Where";
}

public class GotoPlayerCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "gotoplayer", "g2p", "teleport to a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, AllScriptGames, true)
{
    protected override string ScriptCommand => "Goto";
}

public class PlayerToMeCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "playertome", "p2m", "teleport a player to you",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, AllScriptGames, true)
{
    protected override string ScriptCommand => "PlayerToMe";
}

public class GotoCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "goto", "g2", "teleport to a position",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, AllScriptGames, false, Required("x"), Required("y"), Required("z"))
{
    protected override string ScriptCommand => "Goto";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent)
    {
        var args = (gameEvent.Data ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var data = new Dictionary<string, string>();

        foreach (var (axis, text) in new[] { "x", "y", "z" }.Zip(args))
        {
            if (GetNumber(gameEvent, text, -200000, 200000) is not { } number) return null;
            data[axis] = number.ToString(CultureInfo.InvariantCulture);
        }

        return data;
    }

    protected override bool TryGetTarget(GameEvent gameEvent, out EFClient? target)
    {
        target = null;
        return true;
    }
}

public class ReturnCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : SelfOrPlayerCommand(config, translationLookup, state, "return", "ret", "teleports yourself or a player back to before the last teleport",
        Data.Models.Client.EFClient.Permission.SeniorAdmin)
{
    protected override string ScriptCommand => "Return";
}

public class KillPlayerCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "kill", "kpl", "kill a player",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, AllScriptGames, true)
{
    protected override string ScriptCommand => "Kill";
}

public class SetSpectatorCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "setspectator", "spec", "sets a player as spectator",
        Data.Models.Client.EFClient.Permission.Administrator, AllScriptGames, true)
{
    public override string Category => CommandCategories.Players;
    protected override string ScriptCommand => "SetSpectator";
}

public class SpectateCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "spectate", "spt", "makes you a spectator who watches a player",
        Data.Models.Client.EFClient.Permission.Administrator, AllScriptGames, true)
{
    public override string Category => CommandCategories.Players;
    protected override string ScriptCommand => "Spectate";
}

public class EndRoundCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "endround", "er", "ends the round as if its time was up",
        Data.Models.Client.EFClient.Permission.Administrator)
{
    public override string Category => CommandCategories.Server;
    protected override string ScriptCommand => "EndRound";
}

public class GiveKillstreakCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "killstreak", "gks", "gives a player a killstreak",
        Data.Models.Client.EFClient.Permission.SeniorAdmin, KillstreakGames, true, Required("killstreak name"))
{
    protected override string ScriptCommand => "GiveKillstreak";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["killstreak"] = gameEvent.Data };
}

public class SetVisionCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "vision", "vis", "switches your view to thermal, night or off",
        Data.Models.Client.EFClient.Permission.Administrator, VisionGames, false, Required("thermal|night|off"))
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
    : GameInterfaceCommand(config, translationLookup, state, "perk", "gpk", "gives a player a perk",
        Data.Models.Client.EFClient.Permission.Owner, PerkGames, true, Required("perk name"))
{
    protected override string ScriptCommand => "GivePerk";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["perk"] = gameEvent.Data };
}

public class GivePointsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "points", "pts", "gives a player points in zombies, or takes them if below 0",
        Data.Models.Client.EFClient.Permission.Owner, ZombiesGames, true, Required("points"))
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "GivePoints";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        GetNumber(gameEvent, gameEvent.Data, -10000000, 10000000) is { } number
            ? new() { ["points"] = number.ToString(CultureInfo.InvariantCulture) }
            : null;
}

public class SpawnPowerupCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "powerup", "pup", "drops a powerup at a player in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ZombiesGames, true, Required("powerup name"))
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "SpawnPowerup";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        new() { ["powerup"] = gameEvent.Data };
}

public class ReviveCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "revive", "rv", "revives a player in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ZombiesGames, true)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "Revive";
}

public class RespawnCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "respawn", "rsp", "brings back a player who is out until the next round in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ZombiesGames, true)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "Respawn";
}

public class TurnOnPowerCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "power", "pwr", "turns on the power in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ZombiesGames)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "TurnOnPower";
}

public class OpenDoorsCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "opendoors", "od", "opens all doors in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ZombiesGames)
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "OpenDoors";
}

public class SetRoundCommand(CommandConfiguration config, ITranslationLookup translationLookup, GameInterfaceState state)
    : GameInterfaceCommand(config, translationLookup, state, "round", "rnd", "goes to a round in zombies",
        Data.Models.Client.EFClient.Permission.Owner, ZombiesGames, false, Required("round"))
{
    public override string Category => CommandCategories.Zombies;
    protected override string ScriptCommand => "SetRound";

    protected override Dictionary<string, string>? GetData(GameEvent gameEvent) =>
        GetNumber(gameEvent, gameEvent.Data, 1, 255) is { } number
            ? new() { ["round"] = number.ToString(CultureInfo.InvariantCulture) }
            : null;
}

#endregion
