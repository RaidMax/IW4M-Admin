using IW4MAdmin.Application.IO;
using IW4MAdmin.Application.Misc;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Dtos;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.RCon;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Context;
using static SharedLibraryCore.Database.Models.EFClient;
using Data.Models;
using Data.Models.Client.Stats;
using Data.Models.Server;
using Humanizer;
using IW4MAdmin.Application.Alerts;
using IW4MAdmin.Application.Commands;
using IW4MAdmin.Application.Plugin.Script;
using IW4MAdmin.Application.Services;
using IW4MAdmin.Plugins.Stats.Helpers;
using Microsoft.EntityFrameworkCore;
using SharedLibraryCore.Alerts;
using SharedLibraryCore.Events.Game;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Events.Server;
using SharedLibraryCore.Interfaces.Events;
using static Data.Models.Client.EFClient;

namespace IW4MAdmin
{
    public class IW4MServer : Server 
    {
        private static readonly SharedLibraryCore.Localization.TranslationLookup loc = Utilities.CurrentLocalization.LocalizationIndex;
        public GameLogEventDetection LogEvent;
        private readonly ITranslationLookup _translationLookup;
        private readonly IMetaServiceV2 _metaService;
        private const int REPORT_FLAG_COUNT = 4;
        private long lastGameTime = 0;

        private readonly IServerStateChecker _stateChecker;
        private readonly IServiceProvider _serviceProvider;
        private readonly IClientNoticeMessageFormatter _messageFormatter;
        private readonly ILookupCache<EFServer> _serverCache;
        private readonly CommandConfiguration _commandConfiguration;
        private EFServer _cachedDatabaseServer;
        private readonly StatManager _statManager;
        private readonly ApplicationConfiguration _appConfig;
        private ServerLatencyMonitoringService _latencyMonitoringService;

        internal ProxiedPlayers ProxiedPlayers { get; }

        public override bool IsErrorState => _stateChecker.IsInErrorState();

        public IW4MServer(
            ServerConfiguration serverConfiguration,
            CommandConfiguration commandConfiguration,
            ITranslationLookup lookup,
            IMetaServiceV2 metaService, 
            IServiceProvider serviceProvider,
            IClientNoticeMessageFormatter messageFormatter,
            ILookupCache<EFServer> serverCache,
            IServerStateChecker stateChecker,
            ProxiedPlayers proxiedPlayers) : base(serviceProvider.GetRequiredService<ILogger<Server>>(), 
#pragma warning disable CS0612
            serviceProvider.GetRequiredService<SharedLibraryCore.Interfaces.ILogger>(), 
#pragma warning restore CS0612
            serverConfiguration,
            serviceProvider.GetRequiredService<IManager>(), 
            serviceProvider.GetRequiredService<IRConConnectionFactory>(),
            serviceProvider.GetRequiredService<IGameLogReaderFactory>(), serviceProvider)
        {
            _translationLookup = lookup;
            _metaService = metaService;
            _serviceProvider = serviceProvider;
            _messageFormatter = messageFormatter;
            _serverCache = serverCache;
            _commandConfiguration = commandConfiguration;
            _statManager = serviceProvider.GetRequiredService<StatManager>();
            _appConfig =  serviceProvider.GetService<ApplicationConfiguration>();
            _stateChecker = stateChecker;
            ProxiedPlayers = proxiedPlayers;
            ProxiedPlayers.Initialize(this);
            
            IGameServerEventSubscriptions.MonitoringStarted += async (gameEvent, token) =>
            {
                if (gameEvent.Server.Id != Id)
                {
                    return;
                }

                await EnsureServerAdded();
                await _statManager.EnsureServerAdded(gameEvent.Server, token);
                
                // Initialize the state checker for fail-state detection (subscribes to events)
                _stateChecker.Initialize(this);
            };
        }

        public override async Task<EFClient> OnClientConnected(EFClient clientFromLog)
        {
            ServerLogger.LogDebug("Client slot #{clientNumber} now reserved", clientFromLog.ClientNumber);

            var client = await Manager.GetClientService().GetUnique(clientFromLog.NetworkId, GameName);
            var foundClient = true;

            // first time client is connecting to server
            if (client == null)
            {
                foundClient = false;
                ServerLogger.LogDebug("Client {client} first time connecting", clientFromLog.ToString());
                clientFromLog.CurrentServer = this;
                client = await Manager.GetClientService().Create(clientFromLog);
            }

            client.CopyAdditionalProperties(clientFromLog);

            if (foundClient)
            {
                client.CurrentAlias = new EFAlias
                {
                    AliasId = client.CurrentAliasId,
                    LinkId = client.AliasLinkId,
                    Name = clientFromLog.Name,
                    IPAddress = clientFromLog.IPAddress
                };
            }

            // Do the player specific stuff
            client.ClientNumber = clientFromLog.ClientNumber;
            client.Score = clientFromLog.Score;
            client.Ping = clientFromLog.Ping;
            client.Team = clientFromLog.Team;
            client.TeamName = clientFromLog.TeamName;
            client.CurrentServer = this;
            client.State = ClientState.Connecting;

            if (!ProxiedPlayers.TryReplace(clientFromLog, client))
            {
                return client;
            }

            var (isHere, move) = await ProxiedPlayers.TakeOverAsync(client);

            if (!isHere)
            {
                ServerLogger.LogInformation("{Client} left before they had joined", client.ToString());
                return client;
            }

            if (move is not null)
            {
                await OnClientMoved(client, move);
                return client;
            }

            ServerLogger.LogDebug("End PreConnect for {client}", client.ToString());
            var e = new GameEvent
            {
                Origin = client,
                Owner = this,
                Type = GameEvent.EventType.Connect
            };

            Manager.AddEvent(e);
            Manager.QueueEvent(new ClientStateInitializeEvent
            {
                Client = client,
                Source = this,
            });

            if (client.Level > Permission.Moderator)
            {
                TellReportCount(client);
            }

            return client;
        }

        /// <summary>
        /// Someone goes on here with the visit they began on another server. That is neither a disconnect there nor a
        /// connect here
        /// </summary>
        private async Task OnClientMoved(EFClient client, ClientMove move)
        {
            var previous = move.PreviousClient;
            await previous.OnMovedAway();

            try
            {
                await ((IW4MServer)previous.CurrentServer).RememberDeparture(previous);
                await JoinClient(client, move);
            }
            catch (Exception ex)
            {
                ServerLogger.LogError(ex, "Could not let in {Client}, who was moved here", client.ToString());
            }

            // they are those of this server, so news to them if there are any
            if (client.Level > Permission.Moderator && Reports.Count > 0)
            {
                TellReportCount(client);
            }
        }

        private void TellReportCount(EFClient client) =>
            client.Tell(loc["SERVER_REPORT_COUNT_V2"].FormatExt(Reports.Count));

        /// <summary>
        /// Checks if someone may be here, and shows them. Bans and the rules for names and reserved slots hold for those
        /// who were moved here as well
        /// </summary>
        private async Task JoinClient(EFClient client, ClientMove move = null)
        {
            if (client.State == ClientState.Unknown)
            {
                return; // they left already
            }

            ChatHistory.Add(new ChatInfo
            {
                ClientId = client.ClientId,
                Name = client.Name,
                Message = "CONNECTED",
                MovedFrom = move?.From.Name,
                MovedTo = move?.To.Name,
                Time = DateTime.UtcNow
            });

            var clientTag = await _metaService.GetPersistentMetaByLookup(EFMeta.ClientTagV2,
                EFMeta.ClientTagNameV2, client.ClientId, Manager.CancellationToken);

            if (clientTag?.Value != null)
            {
                client.Tag = clientTag.Value;
            }

            // checked by their id alone, as on the server they came from. Nothing would do that later
            await (client.HasJoinedWithoutAddress && client.IPAddress is null
                ? client.OnJoinWithoutAddress(_appConfig.EnableImplicitAccountLinking)
                : client.OnJoin(client.IPAddress, _appConfig.EnableImplicitAccountLinking));

            // unless they left meanwhile
            if (client.State != ClientState.Unknown)
            {
                client.State = ClientState.Connected;
            }
        }

        private async Task RememberDeparture(EFClient client)
        {
            ChatHistory.Add(new ChatInfo()
            {
                ClientId = client.ClientId,
                Name = client.Name,
                Message = "DISCONNECTED",
                Time = DateTime.UtcNow
            });

            await _metaService.SetPersistentMeta("LastMapPlayed", CurrentMap.Alias, client.ClientId);
            await _metaService.SetPersistentMeta("LastServerPlayed", Hostname, client.ClientId);
        }

        public override async Task OnClientDisconnected(EFClient client)
        {
            if (GetClientsAsList().All(eachClient => eachClient.NetworkId != client.NetworkId))
            {
                using (LogContext.PushProperty("Server", ToString()))
                {
                    ServerLogger.LogWarning("{client} disconnecting, but they are not connected", client.ToString());
                }
                return;
            }

#if DEBUG == true
            if (client.ClientNumber >= 0)
            {
#endif
                ServerLogger.LogDebug("Client {@client} disconnecting...", new { client=client.ToString(), client.State });

                // another server took them over just now
                if (!ProxiedPlayers.TryRemove(client))
                {
                    return;
                }

                await EndVisitAsync(client);
#if DEBUG == true
            }
#endif
        }

        /// <summary>Tells everyone that someone who is not on the list of players any more has disconnected</summary>
        internal async Task EndVisitAsync(EFClient client)
        {
            await client.OnDisconnect();

            Manager.AddEvent(new GameEvent
            {
                Origin = client,
                Owner = this,
                Type = GameEvent.EventType.Disconnect
            });
        }

        public override async Task ExecuteEvent(GameEvent E)
        {
            using (LogContext.PushProperty("Server", ToString()))
            {
                if (E.IsBlocking)
                {
                    await E.Origin.Lock();
                }

                try
                {
                    if (!await ProcessEvent(E))
                    {
                        return;
                    }

                    Command command = null;
                    if (E.Type == GameEvent.EventType.Command)
                    {
                        if (E.Origin is not null)
                        {
                            var canExecute = true;

                            if (E.Origin.CommandExecutionAttempts > 0 && E.Origin.Level < Permission.Trusted)
                            {
                                var remainingTimeout =
                                    E.Origin.LastCommandExecutionAttempt +
                                    Utilities.GetExponentialBackoffDelay(E.Origin.CommandExecutionAttempts) -
                                    DateTimeOffset.UtcNow;

                                if (remainingTimeout.TotalSeconds > 0)
                                {
                                    if (E.Origin.CommandExecutionAttempts < 2 ||
                                        E.Origin.CommandExecutionAttempts % 5 == 0)
                                    {
                                        E.Origin.Tell(_translationLookup["COMMANDS_BACKOFF_MESSAGE"]
                                            .FormatExt(remainingTimeout.Humanize()));
                                    }

                                    canExecute = false;
                                }
                                else
                                {
                                    E.Origin.CommandExecutionAttempts = 0;
                                }
                            }

                            E.Origin.LastCommandExecutionAttempt = DateTimeOffset.UtcNow;
                            E.Origin.CommandExecutionAttempts++;

                            if (!canExecute)
                            {
                                return;
                            }
                        }

                        try
                        {
                            command = await SharedLibraryCore.Commands.CommandProcessing.ValidateCommand(E, Manager.GetApplicationSettings().Configuration(), _commandConfiguration);
                        }
                        catch (CommandException e)
                        {
                            ServerLogger.LogWarning(e, "Error validating command from event {@Event}", 
                                new { E.Type, E.Data, E.Message, E.Subtype, E.IsRemote, E.CorrelationId });
                            E.FailReason = GameEvent.EventFailReason.Invalid;
                        }
                        
                        if (command != null)
                        {
                            E.Extra = command;
                        }
                    }

                    var canExecuteCommand = Manager.CommandInterceptors.All(interceptor =>
                    {
                        try
                        {
                            return interceptor(E);
                        }
                        catch
                        {
                            return true;
                        }
                    });

                    if (!canExecuteCommand)
                    {
                        E.Origin.Tell(_translationLookup["SERVER_COMMANDS_INTERCEPTED"]);
                    }

                    else if (E.Type == GameEvent.EventType.Command && E.Extra is Command cmd)
                    {
                        ServerLogger.LogInformation("Executing command {Command} for {Client}", cmd.Name,
                            E.Origin.ToString());
                        await cmd.ExecuteAsync(E);
                        Manager.QueueEvent(new ClientExecuteCommandEvent
                        {
                            Command = cmd,
                            Client = E.Origin,
                            Source = this,
                            CommandText = E.Data
                        });
                    }

                    var pluginTasks = Manager.Plugins.Where(plugin => !plugin.IsParser)
                        .Select(plugin => CreatePluginTask(plugin, E));
                    
                    await Task.WhenAll(pluginTasks);
                }

                catch (Exception e) when (PluginApiCompatibility.IsMissingApiException(e))
                {
                    PluginApiCompatibility.NotifyNewerApiRequired(
                        PluginApiCompatibility.TryGetOffendingAssembly(e));
                    if (E.Origin != null && E.Type == GameEvent.EventType.Command)
                    {
                        E.Origin.Tell(_translationLookup["SERVER_ERROR_COMMAND_INGAME"]);
                    }
                }

                catch (Exception e)
                {
                    ServerLogger.LogError(e, "Unexpected exception occurred processing event");
                    if (E.Origin != null && E.Type == GameEvent.EventType.Command)
                    {
                        E.Origin.Tell(_translationLookup["SERVER_ERROR_COMMAND_INGAME"]);
                    }
                }

                finally
                {
                    if (E.IsBlocking)
                    {
                        E.Origin?.Unlock();
                    }
                }
            }
        }

        private async Task CreatePluginTask(IPlugin plugin, GameEvent gameEvent)
        {
            // we don't want to run the events on parser plugins
            if (plugin is ScriptPlugin { IsParser: true })
            {
                return;
            }

            using var tokenSource = new CancellationTokenSource();
            tokenSource.CancelAfter(Utilities.DefaultCommandTimeout);

            try
            {
                await plugin.OnEventAsync(gameEvent, this);
            }
            catch (OperationCanceledException)
            {
                ServerLogger.LogWarning("Timed out executing event {EventType} for {Plugin}", gameEvent.Type,
                    plugin.Name);
            }
            catch (Exception ex)
            {
                Console.WriteLine(loc["SERVER_PLUGIN_ERROR"].FormatExt(plugin.Name, ex.GetType().Name));
                ServerLogger.LogError(ex, "Could not execute {methodName} for plugin {plugin}", 
                    nameof(plugin.OnEventAsync), plugin.Name);
            }
        }

        /// <summary>
        /// Perform the server specific tasks when an event occurs 
        /// </summary>
        /// <param name="E"></param>
        /// <returns></returns>
        protected override async Task<bool> ProcessEvent(GameEvent E)
        {
            using (LogContext.PushProperty("Server", ToString()))
                using (LogContext.PushProperty("EventType", E.Type))
            {
                ServerLogger.LogDebug("processing event of type {type}", E.Type);

                if (E is ClientMessageEvent { Source: GameEvent.EventSource.Log } logged)
                {
                    await OnClientNameUpdated(E.Origin, logged.ClientSlotNumber, logged.ClientName, GameEvent.EventSource.Log);
                }

                if (E.Type == GameEvent.EventType.ConnectionLost)
                {
                    var exception = E.Extra as Exception;
                    ServerLogger.LogError(exception,
                        "Connection lost with {server}", ToString());

                    if (!Manager.GetApplicationSettings().Configuration().IgnoreServerConnectionLost)
                    {
                        Console.WriteLine(loc["SERVER_ERROR_COMMUNICATION"].FormatExt($"{ListenAddress}:{ListenPort}"));
                        
                        var alert = Alert.AlertState.Build().OfType(E.Type.ToString())
                            .WithCategory(Alert.AlertCategory.Error)
                            .FromSource("System")
                            .WithMessage(loc["SERVER_ERROR_COMMUNICATION"].FormatExt($"{ListenAddress}:{ListenPort}"))
                            .ExpiresIn(TimeSpan.FromDays(1));
                        
                        Manager.AlertManager.AddAlert(alert);
                    }
      
                    Throttled = true;
                }

                else if (E.Type == GameEvent.EventType.ConnectionRestored)
                {
                    ServerLogger.LogInformation(
                        "Connection restored with {Server}", ToString());
                    
                    if (!Manager.GetApplicationSettings().Configuration().IgnoreServerConnectionLost)
                    {
                        Console.WriteLine(loc["MANAGER_CONNECTION_REST"].FormatExt($"{ListenAddress}:{ListenPort}"));
                        
                        var alert = Alert.AlertState.Build().OfType(E.Type.ToString())
                            .WithCategory(Alert.AlertCategory.Information)
                            .FromSource("System")
                            .WithMessage(loc["MANAGER_CONNECTION_REST"].FormatExt($"{ListenAddress}:{ListenPort}"))
                            .ExpiresIn(TimeSpan.FromDays(1));

                        Manager.AlertManager.AddAlert(alert);
                    }

                    if (!string.IsNullOrEmpty(CustomSayName))
                    {
                        await this.SetDvarAsync("sv_sayname", CustomSayName, Manager.CancellationToken);
                    }

                    Throttled = false;
                }

                else if (E.Type == GameEvent.EventType.ChangePermission)
                {
                    var newPermission = (Permission) E.Extra;
                    var oldPermission = E.Target.Level;
                    ServerLogger.LogInformation("{origin} is setting {target} to permission level {newPermission}",
                        E.Origin.ToString(), E.Target.ToString(), newPermission);
                    await Manager.GetClientService().UpdateLevel(newPermission, E.Target, E.Origin);
                    
                    Manager.QueueEvent(new ClientPermissionChangeEvent
                    {
                        Client = E.Origin,
                        Source = this, 
                        OldPermission = oldPermission,
                        NewPermission = newPermission
                    });
                }

                else if (E.Type == GameEvent.EventType.Connect)
                {
                    // they can have left or moved on since, and those are done with
                    if (E.Origin.State == ClientState.Connecting)
                    {
                        ProxiedPlayers.OnConnecting(E.Origin);
                        // before OnJoin, which saves the client
                        E.Origin.Connections += 1;
                        await JoinClient(E.Origin);

                        try
                        {
                            var factory = _serviceProvider.GetRequiredService<IDatabaseContextFactory>();
                            await using var context = factory.CreateContext(enableTracking: false);

                            var messageCount = await context.InboxMessages
                                .CountAsync(msg => msg.DestinationClientId == E.Origin.ClientId && !msg.IsDelivered);
      
                            if (messageCount > 0)
                            {
                                E.Origin.Tell(_translationLookup["SERVER_JOIN_OFFLINE_MESSAGES"]);
                            }
                        }
                        catch (Exception ex)
                        {
                            ServerLogger.LogError(ex, "Could not get offline message count for {Client}", E.Origin.ToString());
                            throw;
                        }
                    }
                }

                else if (E.Type == GameEvent.EventType.PreConnect)
                {
                    ServerLogger.LogInformation("Detected PreConnect for {client} from {source}", E.Origin.ToString(), E.Source);
                    // we don't want to track bots in the database at all if ignore bots is requested
                    if (E.Origin.IsBot && Manager.GetApplicationSettings().Configuration().IgnoreBots)
                    {
                        return false;
                    }

                    if (E.Origin.CurrentServer == null)
                    {
                        ServerLogger.LogWarning("Preconnecting client {client} did not have a current server specified",
                            E.Origin.ToString());
                        E.Origin.CurrentServer = this;
                    }

                    var existingClient = GetClientsAsList().FirstOrDefault(_client => _client.Equals(E.Origin));

                    // they're already connected
                    if (existingClient != null && existingClient.ClientNumber == E.Origin.ClientNumber &&
                        !E.Origin.IsBot)
                    {
                        ServerLogger.LogInformation("{client} is already connected, so we are ignoring their PreConnect",
                            E.Origin.ToString());
                        return false;
                    }

                    // this happens for some reason rarely where the client spots get out of order
                    // possible a connect/reconnect game event before we get to process it here 
                    // it appears that new games decide to switch client slots between maps (even if the clients aren't disconnecting)
                    // bots can have duplicate names which causes conflicting GUIDs
                    if (existingClient != null && existingClient.ClientNumber != E.Origin.ClientNumber &&
                             !E.Origin.IsBot)
                    {
                        ServerLogger.LogWarning(
                            "client {client} is trying to connect in client slot {newClientSlot}, but they are already registered in client slot {oldClientSlot}, swapping...",
                            E.Origin.ToString(), E.Origin.ClientNumber, existingClient.ClientNumber);
                        // we need to remove them so the client spots can swap
                        await OnClientDisconnected(Clients[existingClient.ClientNumber]);
                    }

                    if (Clients[E.Origin.ClientNumber] == null)
                    {
                        ServerLogger.LogDebug("Begin PreConnect for {origin}", E.Origin.ToString());
                        // we can go ahead and put them in so that they don't get re added
                        ProxiedPlayers.Expect(E.Origin);
                        try
                        {
                            E.Origin.GameName = (Reference.Game)GameName;
                            E.Origin = await OnClientConnected(E.Origin);
                            E.Target = E.Origin;
                        }

                        catch (Exception ex)
                        {
                            Console.WriteLine($"{loc["SERVER_ERROR_ADDPLAYER"]} {E.Origin}");
                            ServerLogger.LogError(ex, "Could not add player {player}", E.Origin.ToString());

                            if (Clients[E.Origin.ClientNumber] is { } failed)
                            {
                                ProxiedPlayers.TryRemove(failed);
                            }

                            return false;
                        }

                    }

                    // for some reason there's still a client in the spot
                    else
                    {
                        ServerLogger.LogWarning(
                            "{origin} is connecting but {existingClient} is currently in that client slot",
                            E.Origin.ToString(), Clients[E.Origin.ClientNumber].ToString());
                    }
                }

                else if (E.Type == GameEvent.EventType.Flag)
                {
                    DateTime? expires = null;

                    if (E.Extra is TimeSpan ts)
                    {
                        expires = DateTime.UtcNow + ts;
                    }

                    // todo: maybe move this to a seperate function
                    var newPenalty = new EFPenalty()
                    {
                        Type = EFPenalty.PenaltyType.Flag,
                        Expires = expires,
                        Offender = E.Target,
                        Offense = E.Data,
                        Punisher = E.ImpersonationOrigin ?? E.Origin,
                        When = DateTime.UtcNow,
                        Link = E.Target.AliasLink
                    };

                    await Manager.GetPenaltyService().Create(newPenalty);
                    E.Target.SetLevel(Permission.Flagged, E.Origin);
                    
                    Manager.QueueEvent(new ClientPenaltyEvent
                    {
                        Client = E.Target,
                        Penalty = newPenalty
                    });
                }

                else if (E.Type == GameEvent.EventType.Unflag)
                {
                    var unflagPenalty = new EFPenalty
                    {
                        Type = EFPenalty.PenaltyType.Unflag,
                        Expires = DateTime.UtcNow,
                        Offender = E.Target,
                        Offense = E.Data,
                        Punisher = E.ImpersonationOrigin ?? E.Origin,
                        When = DateTime.UtcNow,
                        Link = E.Target.AliasLink
                    };

                    E.Target.SetLevel(Permission.User, E.Origin);
                    await Manager.GetPenaltyService().RemoveActivePenalties(E.Target.AliasLinkId, E.Target.NetworkId,
                        E.Target.GameName, E.Target.CurrentAlias?.IPAddress, [EFPenalty.PenaltyType.Flag]);
                    await Manager.GetPenaltyService().Create(unflagPenalty);
                    
                    Manager.QueueEvent(new ClientPenaltyRevokeEvent
                    {
                        Client = E.Target,
                        Penalty = unflagPenalty
                    });
                }

                else if (E.Type == GameEvent.EventType.Report)
                {
                    Reports.Add(new Report()
                    {
                        Origin = E.Origin,
                        Target = E.Target,
                        Reason = E.Data,
                        ReportedOn = DateTime.UtcNow
                    });

                    var newReport = new EFPenalty()
                    {
                        Type = EFPenalty.PenaltyType.Report,
                        Expires = DateTime.UtcNow,
                        Offender = E.Target,
                        Offense = E.Message,
                        Punisher = E.ImpersonationOrigin ?? E.Origin,
                        Active = true,
                        When = DateTime.UtcNow,
                        Link = E.Target.AliasLink
                    };

                    await Manager.GetPenaltyService().Create(newReport);

                    var reportNum = await Manager.GetClientService().GetClientReportCount(E.Target.ClientId);
                    var canBeAutoFlagged = await Manager.GetClientService().CanBeAutoFlagged(E.Target.ClientId);

                    if (!E.Target.IsPrivileged() && reportNum >= REPORT_FLAG_COUNT && canBeAutoFlagged)
                    {
                        E.Target.Flag(
                            Utilities.CurrentLocalization.LocalizationIndex["SERVER_AUTO_FLAG_REPORT"]
                                .FormatExt(reportNum), Utilities.IW4MAdminClient(E.Owner));
                    }
                    
                    Manager.QueueEvent(new ClientPenaltyEvent
                    {
                        Client = E.Target,
                        Penalty = newReport,
                        Source = this
                    });
                }

                else if (E.Type == GameEvent.EventType.TempBan)
                {
                    await TempBan(E.Data, (TimeSpan) E.Extra, E.Target, E.ImpersonationOrigin ?? E.Origin);
                }

                else if (E.Type == GameEvent.EventType.Ban)
                {
                    bool isEvade = E.Extra != null ? (bool) E.Extra : false;
                    await Ban(E.Data, E.Target, E.ImpersonationOrigin ?? E.Origin, isEvade);
                }

                else if (E.Type == GameEvent.EventType.Unban)
                {
                    await Unban(E.Data, E.Target, E.ImpersonationOrigin ?? E.Origin);
                }

                else if (E.Type == GameEvent.EventType.Kick)
                {
                    await Kick(E.Data, E.Target, E.ImpersonationOrigin ?? E.Origin, E.Extra as EFPenalty);
                }

                else if (E.Type == GameEvent.EventType.Warn)
                {
                    await Warn(E.Data, E.Target, E.ImpersonationOrigin ?? E.Origin);
                }

                else if (E.Type == GameEvent.EventType.Disconnect)
                {
                    await RememberDeparture(E.Origin);
                }

                else if (E.Type == GameEvent.EventType.PreDisconnect)
                {
                    ServerLogger.LogInformation("Detected PreDisconnect for {client} from {source}", 
                        E.Origin.ToString(), E.Source);
                    bool isPotentialFalseQuit = E.GameTime.HasValue && E.GameTime.Value == lastGameTime;

                    if (isPotentialFalseQuit)
                    {
                        ServerLogger.LogDebug(
                            "Received PreDisconnect event for {origin}, but it occured at game time {gameTime}, which is the same last map change, so we're ignoring",
                            E.Origin.ToString(), E.GameTime);
                        return false;
                    }

                    // predisconnect comes from minimal rcon polled players and minimal log players
                    // so we need to disconnect the "full" version of the client
                    var client = GetClientsAsList().FirstOrDefault(_client => _client.Equals(E.Origin));

                    if (client == null)
                    {
                        // this can happen when the status picks up the connect before the log does
                        ServerLogger.LogInformation(
                            "Ignoring PreDisconnect for {origin} because they are no longer on the client list",
                            E.Origin.ToString());
                        return false;
                    }

                    else if (client.State != ClientState.Unknown)
                    {
                        if (await ProxiedPlayers.IsMovingAwayAsync(client) && ProxiedPlayers.TryAwaitArrival(client))
                        {
                            return true;
                        }

                        await OnClientDisconnected(client);
                        return true;
                    }

                    else
                    {
                        ServerLogger.LogWarning(
                            "Expected disconnecting client {client} to be in state {state}, but is in state {clientState}",
                            client.ToString(), ClientState.Connected.ToString(), client.State);
                        return false;
                    }
                }

                else if (E.Type == GameEvent.EventType.Update)
                {
                    ServerLogger.LogDebug("Begin Update for {origin}", E.Origin.ToString());
                    await OnClientUpdate(E.Origin);
                }

                else if (E.Type == GameEvent.EventType.Say)
                {
                    if (E.Data?.Length > 0)
                    {
                        string message = E.Data;
                        if (E.Data.IsQuickMessage())
                        {
                            try
                            {
                                message = _serviceProvider.GetRequiredService<DefaultSettings>()
                                    .QuickMessages
                                    .First(_qm => _qm.Game == GameName)
                                    .Messages[E.Data.Substring(1)];
                            }
                            catch
                            {
                                message = E.Data.Substring(1);
                            }
                        }

                        ChatHistory.Add(new ChatInfo
                        {
                            ClientId = E.Origin.ClientId,
                            Name = E.Origin.Name,
                            Message = message,
                            Time = DateTime.UtcNow,
                            IsHidden = !string.IsNullOrEmpty(GamePassword)
                        });
                    }
                }

                else if (E.Type == GameEvent.EventType.MapChange)
                {
                    ServerLogger.LogInformation("New map loaded - {ClientCount} active players", ClientNum);

                    // iw4 doesn't log the game info
                    if (E.Extra == null)
                    {
                        var dict = await this.GetInfoAsync(new TimeSpan(0, 0, 20));

                        if (dict == null)
                        {
                            ServerLogger.LogWarning("Map change event response doesn't have any data");
                        }

                        else
                        {
                            if (dict.ContainsKey("gametype"))
                            {
                                UpdateGametype(dict["gametype"]);
                            }

                            if (dict.ContainsKey("hostname"))
                            {
                                UpdateHostname(dict["hostname"]);
                            }

                            var newMapName = dict.ContainsKey("mapname")
                                ? dict["mapname"] ?? CurrentMap.Name
                                : CurrentMap.Name;
                            UpdateMap(newMapName);
                        }
                    }

                    else
                    {
                        var dict = (Dictionary<string, string>)E.Extra;
                        
                        if (dict.ContainsKey("g_gametype"))
                        {
                            UpdateGametype(dict["g_gametype"]);
                        }

                        if (dict.ContainsKey("sv_hostname"))
                        {
                            UpdateHostname(dict["sv_hostname"]);
                        }

                        if (dict.ContainsKey("sv_maxclients"))
                        {
                            UpdateMaxPlayers(int.Parse(dict["sv_maxclients"]));
                        }

                        else if (dict.ContainsKey("com_maxclients"))
                        {
                            UpdateMaxPlayers(int.Parse(dict["com_maxclients"]));
                        }
                        
                        else if (dict.ContainsKey("com_maxplayers"))
                        {
                            UpdateMaxPlayers(int.Parse(dict["com_maxplayers"]));
                        }

                        if (dict.ContainsKey("mapname"))
                        {
                            UpdateMap(dict["mapname"]);
                        }
                    }

                    if (E.GameTime.HasValue)
                    {
                        lastGameTime = E.GameTime.Value;
                    }

                    MatchStartTime = DateTime.Now;
                }

                else if (E.Type == GameEvent.EventType.MapEnd)
                {
                    ServerLogger.LogInformation("Game ending...");

                    if (E.GameTime.HasValue)
                    {
                        lastGameTime = E.GameTime.Value;
                    }

                    MatchEndTime = DateTime.Now;
                }

                else if (E.Type == GameEvent.EventType.Tell)
                {
                    await Tell(E.Message, E.Target);
                }

                else if (E.Type == GameEvent.EventType.Broadcast)
                {
                    if (!Utilities.IsDevelopment && E.Data != null) // hides broadcast when in development mode
                    {
                        // plugins can raise one with nothing but the command for it
                        await (E.Message is null
                            ? E.Owner.ExecuteCommandAsync(E.Data)
                            : E.Owner.Connection.SayAsync(E.Message, CancellationToken.None));
                    }
                }
                
                else if (E.Type == GameEvent.EventType.JoinTeam)
                {
                    E.Origin.UpdateTeam(E.Extra as string);
                }

                if (ChatHistory.Count > ClientNum * 5)
                {
                    ProxiedPlayers.TrimChatHistory();
                }

                return true;
            }
        }

        /// <summary>The address the server says it has (<c>net_ip</c>), which can differ from the configured one.</summary>
        private string _reportedAddress;

        /// <summary>
        /// Where older versions stored this server: under the address it reports instead of the one in the
        /// configuration. Null when that says nothing, or another server could be the one stored there.
        /// </summary>
        private string GetPreviousEndPoint()
        {
            if (!IPAddress.TryParse(_reportedAddress, out var address) || address.Equals(IPAddress.Any))
            {
                return null;
            }

            var endPoint = $"{_reportedAddress}:{ListenPort}";
            var isConfigured = _appConfig.Servers?.Any(server => server.Endpoint == endPoint) ?? false;
            var isShared = Manager.GetServers().OfType<IW4MServer>().Any(server => server.Id != Id &&
                $"{server._reportedAddress}:{server.ListenPort}" == endPoint);

            return isConfigured || isShared ? null : endPoint;
        }

        /// <summary>
        /// Statistics belong to the address a server is monitored at, so a server that is monitored at another one
        /// starts without any. That is not always meant.
        /// </summary>
        private async Task LogSimilarServer()
        {
            var monitored = Manager.GetServers().Select(server => server.Id).ToHashSet();
            var similar = await _serverCache.FirstAsync(server => server.Port == ListenPort &&
                server.GameName == GameCode && server.EndPoint != Id && !monitored.Contains(server.EndPoint));

            if (similar is not null)
            {
                ServerLogger.LogWarning("Server {Id} is new and starts without statistics. There are some for {OtherId}, " +
                    "which has the same game and port and is not monitored. If it is the same server, monitor it at that " +
                    "address to keep them", Id, similar.EndPoint);
            }
        }

        private static readonly SemaphoreSlim PerformanceBucketLock = new(1, 1);

        public async Task EnsureServerAdded()
        {
            var gameServer = await _serverCache
                .FirstAsync(server => server.EndPoint == Id);

            var previousEndPoint = gameServer is null ? GetPreviousEndPoint() : null;

            if (previousEndPoint is not null)
            {
                gameServer = await _serverCache.FirstAsync(server => server.EndPoint == previousEndPoint &&
                    (server.GameName is null || server.GameName == GameCode));
            }

            var isMoved = gameServer is not null && gameServer.EndPoint != Id;

            if (gameServer == null)
            {
                await LogSimilarServer();

                gameServer = new EFServer
                {
                    Port = ListenPort,
                    EndPoint = Id,
                    ServerId = BuildLegacyDatabaseId(),
                    GameName = (Reference.Game?)GameName,
                    HostName = ServerName
                };

                await _serverCache.AddAsync(gameServer);
            }

            await using var context = _serviceProvider.GetRequiredService<IDatabaseContextFactory>()
                .CreateContext(enableTracking: false);

            context.Servers.Attach(gameServer);

            if (isMoved)
            {
                ServerLogger.LogInformation("Server {Id} was stored as {PreviousEndPoint}, keeping its entry and history",
                    Id, previousEndPoint);
                gameServer.EndPoint = Id;
                context.Entry(gameServer).Property(property => property.EndPoint).IsModified = true;
            }

            // we want to set the gamename up if it's never been set, or it changed
            if (!gameServer.GameName.HasValue || gameServer.GameName.Value != GameCode)
            {
                gameServer.GameName = GameCode;
                context.Entry(gameServer).Property(property => property.GameName).IsModified = true;
            }

            if (gameServer.HostName == null || gameServer.HostName != ServerName)
            {
                gameServer.HostName = ServerName;
                context.Entry(gameServer).Property(property => property.HostName).IsModified = true;
            }

            var normalizedPerformanceCode = PerformanceCode?.ToLowerInvariant();
            if (gameServer.PerformanceBucket?.Code != normalizedPerformanceCode && !string.IsNullOrEmpty(normalizedPerformanceCode))
            {
                // Servers start in parallel and often share a bucket.
                await PerformanceBucketLock.WaitAsync();
                try
                {
                    var bucket = await context.Set<Data.Models.Client.Stats.EFPerformanceBucket>()
                        .FirstOrDefaultAsync(b => b.Code == normalizedPerformanceCode);

                    if (bucket == null)
                    {
                        bucket = new Data.Models.Client.Stats.EFPerformanceBucket { Code = normalizedPerformanceCode };
                        context.Add(bucket);
                        await context.SaveChangesAsync();
                    }

                    gameServer.PerformanceBucketId = bucket.PerformanceBucketId;
                }
                finally
                {
                    PerformanceBucketLock.Release();
                }

                context.Entry(gameServer).Property(p => p.PerformanceBucketId).IsModified = true;
            }

            if (gameServer.IsPasswordProtected != !string.IsNullOrEmpty(GamePassword))
            {
                gameServer.IsPasswordProtected = !string.IsNullOrEmpty(GamePassword);
                context.Entry(gameServer).Property(property => property.IsPasswordProtected).IsModified = true;
            }

            await context.SaveChangesAsync();
            _cachedDatabaseServer = gameServer;
        }

        private async Task OnClientUpdate(EFClient origin)
        {
            var client = GetClientsAsList().FirstOrDefault(c => c.NetworkId == origin.NetworkId);

            if (client == null)
            {
                ServerLogger.LogWarning("{Origin} expected to exist in client list for update, but they do not", origin.ToString());
                return;
            }

            client.Ping = origin.Ping;
            client.Score = origin.Score;
            await OnClientNameUpdated(client, origin.ClientNumber, origin.Name, GameEvent.EventSource.Status);

            // update their IP if it hasn't been set yet
            if (client.IPAddress == null &&
                !client.IsBot &&
                client.State == ClientState.Connected &&
                !(client.HasJoinedWithoutAddress && origin.IPAddress == null))
            {
                try
                {
                    var enableImplicitLinking = _appConfig.EnableImplicitAccountLinking;
                    await (origin.IsAddressUnknown
                        ? client.OnJoinWithoutAddress(enableImplicitLinking)
                        : client.OnJoin(origin.IPAddress, enableImplicitLinking));
                }

                catch (Exception e)
                {
                    using(LogContext.PushProperty("Server", ToString()))
                    {
                        ServerLogger.LogError(e, "Could not execute on join for {origin}", origin.ToString());
                    }
                }
            }

            else if ((client.IPAddress != null || origin.IsAddressUnknown) && client.State == ClientState.Disconnecting ||
                client.Level == Permission.Banned)
            {
                ServerLogger.LogWarning("{Client} state is Unknown (probably kicked), but they are still connected. trying to kick again...", origin.ToString());
                await client.CanConnect(client.IPAddress, Manager.GetApplicationSettings().Configuration().EnableImplicitAccountLinking);
            }
        }

        /// <summary>
        /// Takes over the name of someone who changed it while they are on. Status and the game log can spell the same
        /// name differently, and either can be late, so a name is only new if its source had another one before
        /// </summary>
        private async Task OnClientNameUpdated(EFClient client, int clientNumber, string name, GameEvent.EventSource source)
        {
            // bots, and players without an id of their own, are known by their name
            var isKnownByName = client.IsBot;
            var isInSlot = client.State == ClientState.Connected && client.ClientNumber == clientNumber;

            if (isKnownByName || !isInSlot || string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            var lastName = client.GetAdditionalProperty<string>($"{source}Name");
            client.SetAdditionalProperty($"{source}Name", name);

            var isSameName = name == lastName || IsNameOf(client, name);
            // some logs add to a name, such as a clan tag, and those are left to status
            var isLeftToStatus = source == GameEvent.EventSource.Log && !IsNameOf(client, lastName);

            if (isSameName || isLeftToStatus)
            {
                return;
            }

            var oldName = WithoutColorReset(client.Name);
            client.Name = WithoutColorReset(name).CapClientName(EFAlias.MAX_NAME_LENGTH);

            // nobody has heard of them yet, and it is saved with their address
            if (client.IPAddress is null && !client.HasJoinedWithoutAddress)
            {
                return;
            }

            ServerLogger.LogInformation("{Client} was called {OldName} before", client.ToString(), oldName);

            ChatHistory.Add(new ChatInfo
            {
                ClientId = client.ClientId,
                Name = client.Name,
                OldName = oldName,
                Message = string.Empty,
                Time = DateTime.UtcNow
            });

            try
            {
                await Manager.GetClientService().UpdateAlias(client);
            }
            catch (Exception ex)
            {
                ServerLogger.LogError(ex, "Could not save the new name of {Client}", client.ToString());
            }

            Manager.QueueEvent(new ClientNameChangeEvent
            {
                Client = client,
                Source = this,
                OldName = oldName,
                NewName = client.Name
            });
        }

        private static bool IsNameOf(EFClient client, string name) => name is not null &&
            (client.Name == name.CapClientName(EFAlias.MAX_NAME_LENGTH) ||
             client.Name == WithoutColorReset(name).CapClientName(EFAlias.MAX_NAME_LENGTH) ||
             WithoutColorReset(client.Name) == WithoutColorReset(name));

        // status puts it after each name
        private static string WithoutColorReset(string name) => name.EndsWith("^7") ? name[..^2].TrimEnd() : name;

        /// <summary>
        /// lists the connecting and disconnecting clients via RCon response
        /// array index 0 = connecting clients
        /// array index 1 = disconnecting clients
        /// array index 2 = updated clients
        /// </summary>
        /// <returns></returns>
        async Task<List<EFClient>[]> PollPlayersAsync(CancellationToken token)
        {
            if (!Connection.IsLive && DateTime.Now - (MatchEndTime ?? MatchStartTime) < TimeSpan.FromSeconds(15))
            {
                ServerLogger.LogDebug("Skipping status poll attempt because the match ended recently");
                return null;
            }
 
            var currentClients = GetClientsAsList();
            var statusResponse = await this.GetStatusAsync(token);

            if (statusResponse is null)
            {
                return null;
            }

            var polledClients = ProxiedPlayers.FilterStatus(statusResponse.Clients, currentClients);

            if (Manager.GetApplicationSettings().Configuration().IgnoreBots)
            {
                polledClients = polledClients.Where(c => !c.IsBot);
            }
            var disconnectingClients = currentClients.Except(polledClients);
            LogPlayersNeverListed(disconnectingClients, statusResponse.RawResponse);
            var connectingClients = polledClients.Except(currentClients);
            var updatedClients = polledClients.Except(connectingClients).Except(disconnectingClients);

            UpdateMap(statusResponse.Map);
            UpdateGametype(statusResponse.GameType);
            UpdateHostname(statusResponse.Hostname);
            UpdateMaxPlayers(statusResponse.MaxClients);

            // Check and update fail-state status
            _stateChecker.CheckAndUpdateFailState();

            return new []
            {
                connectingClients.ToList(),
                disconnectingClients.ToList(),
                updatedClients.ToList()
            };
        }

        /// <summary>
        /// A player the game log let in, but who is removed before status ever gave their address, may still be
        /// playing. Only the reply itself can tell why, so log what it has in their slot.
        /// </summary>
        private void LogPlayersNeverListed(IEnumerable<EFClient> disconnectingClients, string[] statusLines)
        {
            foreach (var client in disconnectingClients.Where(client => client is { IsBot: false, IPAddress: null, HasJoinedWithoutAddress: false }))
            {
                var slot = client.ClientNumber.ToString();
                var listed = (statusLines ?? []).Select(line => line.Trim())
                    .Where(line => line.Split(' ', 2)[0] == slot).ToList();
                ServerLogger.LogWarning("Removing {Client}, who status never recognised. It has this in their slot: {StatusLine}",
                    client.ToString(), listed.Count > 0 ? string.Join(" | ", listed) : "nothing");
            }
        }

        public override async Task<long> GetIdForServer(Server server = null)
        {
            server ??= this;

            return (await _serverCache.FirstAsync(cachedServer =>
                cachedServer.EndPoint == server.Id || cachedServer.ServerId == server.EndPoint)).ServerId;
        }

        private long BuildLegacyDatabaseId()
        {
            long id = HashCode.Combine(ListenAddress, ListenPort);
            return id < 0 ? Math.Abs(id) : id;
        }

        private void UpdateMap(string mapName)
        {
            if (string.IsNullOrEmpty(mapName))
            {
                return;
            }
            
            var foundMap = Maps.Find(m => m.Name == mapName) ?? new Map
            {
                Alias = mapName,
                Name = mapName
            };

            if (foundMap == CurrentMap)
            {
                return;
            }

            CurrentMap = foundMap;
            
            using(LogContext.PushProperty("Server", Id))
            {
                ServerLogger.LogDebug("Updating map to {@CurrentMap}", CurrentMap);
            }
        }

        private void UpdateGametype(string gameType)
        {
            if (string.IsNullOrEmpty(gameType))
            {
                return;
            }
            
            Gametype = gameType;

            using(LogContext.PushProperty("Server", Id))
            {
                ServerLogger.LogDebug("Updating gametype to {Gametype}", gameType);
            }
        }

        private void UpdateHostname(string hostname)
        {
            if (string.IsNullOrEmpty(hostname) || Hostname == hostname)
            {
                return;
            }
            
            using(LogContext.PushProperty("Server", Id))
            {
                ServerLogger.LogDebug("Updating hostname to {HostName}", hostname);
            }

            Hostname = hostname;
        }

        private void UpdateMaxPlayers(int? maxPlayers)
        {
            if (maxPlayers == null || maxPlayers == MaxClients)
            {
                return;
            }
            
            using(LogContext.PushProperty("Server", Id))
            {
                ServerLogger.LogDebug("Updating max clients to {MaxPlayers}", maxPlayers);
            }

            MaxClients = maxPlayers.Value;
        }
        
        private int _isShutDown;

        private async Task ShutdownInternal()
        {
            // a stop that interrupts a status poll is noticed there first, and play time counts only once
            if (Interlocked.Exchange(ref _isShutDown, 1) == 1)
            {
                return;
            }

            foreach (var client in GetClientsAsList())
            {
                await client.OnDisconnect();

                var e = new GameEvent
                {
                    Type = GameEvent.EventType.Disconnect,
                    Owner = this,
                    Origin = client
                };

                Manager.AddEvent(e);

                await e.WaitAsync(Utilities.DefaultCommandTimeout, new CancellationTokenRegistration().Token);
            }

            using var tokenSource = new CancellationTokenSource();
            tokenSource.CancelAfter(Utilities.DefaultCommandTimeout);
            
            Dispose();
            Manager.QueueEvent(new MonitorStopEvent
            {
                Server = this
            });
        }

        private DateTime _lastMessageSent = DateTime.Now;
        private DateTime _lastPlayerCount = DateTime.Now;

        public override async Task<bool> ProcessUpdatesAsync(CancellationToken token)
        {
            try
            {
                if (token.IsCancellationRequested)
                {
                    await ShutdownInternal();
                    return true;
                }

                try
                {
                    if (Manager.GetApplicationSettings().Configuration().RConPollRate == int.MaxValue &&
                        Utilities.IsDevelopment)
                    {
                        return true;
                    }

                    var polledClients = await PollPlayersAsync(token);

                    if (polledClients is null)
                    {
                        return true;
                    }

                    // If fail-state was just detected, disconnect all players
                    if (_stateChecker.ShouldDisconnectPlayersOnFailState())
                    {
                        // Disconnect ALL players (including bots and connecting clients) to prevent false playtime accumulation
                        var allClients = GetClientsAsList().ToList();
                        foreach (var client in allClients)
                        {
                            try
                            {
                                ServerLogger.LogInformation("Disconnecting {Client} due to server fail-state detection", client.ToString());
                                await OnClientDisconnected(client);
                            }
                            catch (Exception ex)
                            {
                                ServerLogger.LogWarning(ex, "Error disconnecting {Client} during fail-state", client.ToString());
                            }
                        }
                    }

                    foreach (var disconnectingClient in polledClients[1]
                                 .Where(client => !client.IsZombieClient /* ignores "fake" zombie clients */))
                    {
                        disconnectingClient.CurrentServer = this;
                        var e = new GameEvent
                        {
                            Type = GameEvent.EventType.PreDisconnect,
                            Origin = disconnectingClient,
                            Owner = this,
                            Source = GameEvent.EventSource.Status
                        };

                        Manager.AddEvent(e);
                        await e.WaitAsync(Utilities.DefaultCommandTimeout, Manager.CancellationToken);
                    }

                    // this are our new connecting clients
                    foreach (var client in polledClients[0].Where(client =>
                                 !string.IsNullOrEmpty(client.Name) && (client.Ping != 999 || client.IsBot)))
                    {
                        client.CurrentServer = this;
                        client.GameName = (Reference.Game)GameName;
                        
                        var e = new GameEvent
                        {
                            Type = GameEvent.EventType.PreConnect,
                            Origin = client,
                            Owner = this,
                            IsBlocking = true,
                            Extra = client.GetAdditionalProperty<string>("BotGuid"),
                            Source = GameEvent.EventSource.Status,
                        };

                        Manager.AddEvent(e);
                        await e.WaitAsync(Utilities.DefaultCommandTimeout, Manager.CancellationToken);
                    }

                    // these are the clients that have updated
                    foreach (var client in polledClients[2])
                    {
                        client.CurrentServer = this;
                        var gameEvent = new GameEvent
                        {
                            Type = GameEvent.EventType.Update,
                            Origin = client,
                            Owner = this
                        };

                        Manager.AddEvent(gameEvent);
                    }

                    if (polledClients[2].Any())
                    {
                        Manager.QueueEvent(new ClientDataUpdateEvent
                        {
                            Clients = new ReadOnlyCollection<EFClient>(polledClients[2]),
                            Server = this,
                            Source = this,
                        });
                    }

                    if (Throttled)
                    {
                        var gameEvent = new GameEvent
                        {
                            Type = GameEvent.EventType.ConnectionRestored,
                            Owner = this,
                            Origin = Utilities.IW4MAdminClient(this),
                            Target = Utilities.IW4MAdminClient(this)
                        };

                        Manager.AddEvent(gameEvent);
                        
                        Manager.QueueEvent(new ConnectionRestoreEvent
                        {
                            Server = this,
                            Source = this
                        });
                    }

                    LastPoll = DateTime.Now;
                }

                catch (NetworkException ex)
                {
                    if (Throttled)
                    {
                        return true;
                    }

                    var gameEvent = new GameEvent
                    {
                        Type = GameEvent.EventType.ConnectionLost,
                        Owner = this,
                        Origin = Utilities.IW4MAdminClient(this),
                        Target = Utilities.IW4MAdminClient(this),
                        Extra = ex,
                        Data = ConnectionErrors.ToString()
                    };

                    Manager.AddEvent(gameEvent);
                    Manager.QueueEvent(new ConnectionInterruptEvent
                    {
                        Server = this,
                        Source = this
                    });
                    
                    return true;
                }
                finally
                {
                    RunServerCollection();
                }

                if (DateTime.Now - _lastMessageSent <=
                    TimeSpan.FromSeconds(Manager.GetApplicationSettings().Configuration().AutoMessagePeriod) ||
                    BroadcastMessages.Count <= 0 || ClientNum <= 0)
                {
                    return true;
                }

                // send out broadcast messages
                var messages =
                    (await this.ProcessMessageToken(Manager.GetMessageTokens(), BroadcastMessages[NextMessage])).Split(
                        Environment.NewLine);
                await BroadcastAsync(messages, token: Manager.CancellationToken);

                NextMessage = NextMessage == BroadcastMessages.Count - 1 ? 0 : NextMessage + 1;
                _lastMessageSent = DateTime.Now;

                return true;
            }

            catch (TaskCanceledException)
            {
                await ShutdownInternal();
                return true;
            }

            // this one is ok
            catch (Exception e) when (e is ServerException || e is RConException)
            {
                using (LogContext.PushProperty("Server", ToString()))
                {
                    ServerLogger.LogWarning(e, "Undesirable exception occured during processing updates");
                }

                return false;
            }

            catch (Exception e)
            {
                using (LogContext.PushProperty("Server", ToString()))
                {
                    ServerLogger.LogError(e, "Unexpected exception occured during processing updates");
                }

                Console.WriteLine(loc["SERVER_ERROR_EXCEPTION"].FormatExt($"[{ListenAddress}:{ListenPort}]"));
                return false;
            }
        }

        private void RunServerCollection()
        {
            if (DateTime.Now - _lastPlayerCount < _appConfig?.ServerDataCollectionInterval)
            {
                return;
            }

            var maxItems = Math.Ceiling(_appConfig!.MaxClientHistoryTime.TotalMinutes /
                                        _appConfig.ServerDataCollectionInterval.TotalMinutes);
                    
            while (ClientHistory.ClientCounts.Count > maxItems) 
            {
                ClientHistory.ClientCounts.RemoveAt(0);
            }

            ClientHistory.ClientCounts.Add(new ClientCountSnapshot
            {
                ClientCount = ClientNum,
                ConnectionInterrupted = Throttled || IsErrorState,
                Time = DateTime.UtcNow,
                Map = CurrentMap.Name,
                MapAlias = CurrentMap.Alias
            });
            
            _lastPlayerCount = DateTime.Now;
        }

        /// <summary>Over RCON, unless a plugin has another way to this server</summary>
        private async Task<IGameServerConnection> ConnectAsync()
        {
            foreach (var provider in _serviceProvider.GetServices<IGameServerConnectionProvider>())
            {
                if (await provider.ConnectAsync(this, ServerConfig, Manager.CancellationToken) is { } connection)
                {
                    return connection;
                }
            }

            return new RConServerConnection(this,
                RConConnectionFactory.CreateConnection(ResolvedIpEndPoint, Password, RconParser.RConEngine));
        }

        public async Task Initialize()
        {
            try
            {
                ResolvedIpEndPoint =
                    new IPEndPoint(
                        (await Dns.GetHostAddressesAsync(ListenAddress)).First(address =>
                            address.AddressFamily == AddressFamily.InterNetwork), ListenPort);
            }
            catch (Exception ex)
            {
                ServerLogger.LogWarning(ex, "Could not resolve hostname or IP for RCon connection {Address}:{Port}", ListenAddress, ListenPort);
                ResolvedIpEndPoint = new IPEndPoint(IPAddress.Parse(ListenAddress), ListenPort);
            }

            RconParser = Manager.AdditionalRConParsers
                .FirstOrDefault(parser =>
                    parser.Version == ServerConfig.RConParserVersion ||
                    parser.Name == ServerConfig.RConParserVersion);

            EventParser = Manager.AdditionalEventParsers
                .FirstOrDefault(parser =>
                    parser.Version == ServerConfig.EventParserVersion ||
                    parser.Name == ServerConfig.RConParserVersion);

            RconParser ??= Manager.AdditionalRConParsers[0];
            EventParser ??= Manager.AdditionalEventParsers[0];

            Connection?.Dispose();
            Connection = await ConnectAsync();
            RemoteConnection = Connection.RemoteConnection;
            RemoteConnection.SetConfiguration(RconParser);

            var version = await this.GetMappedDvarValueOrDefaultAsync<string>("version", token: Manager.CancellationToken);
            Version = version.Value;
            GameName = Utilities.GetGame(version.Value ?? RconParser.Version);
            
            if (GameName == Game.UKN)
            {
                GameName = RconParser.GameName;
            }

            if (version.Value?.Length != 0)
            {
                var matchedRconParser = Manager.AdditionalRConParsers.FirstOrDefault(_parser => _parser.Version == version.Value);
                RconParser.Configuration = matchedRconParser != null ? matchedRconParser.Configuration : RconParser.Configuration;
                EventParser = Manager.AdditionalEventParsers.FirstOrDefault(_parser => _parser.Version == version.Value) ?? EventParser;
                Version = RconParser.Version;
            }

            var svRunning = await this.GetMappedDvarValueOrDefaultAsync<string>("sv_running", token: Manager.CancellationToken);

            if (!string.IsNullOrEmpty(svRunning.Value) && svRunning.Value != "1")
            {
                throw new ServerException(loc["SERVER_ERROR_NOT_RUNNING"].FormatExt(this.ToString()));
            }

            var infoResponse = RconParser.Configuration.CommandPrefixes.RConGetInfo != null ? await this.GetInfoAsync() : null;

            var hostname = (await this.GetMappedDvarValueOrDefaultAsync<string>("sv_hostname", "hostname", infoResponse, token: Manager.CancellationToken)).Value;
            var mapname = (await this.GetMappedDvarValueOrDefaultAsync<string>("mapname", infoResponse: infoResponse, token: Manager.CancellationToken)).Value;
            var maxplayers = (await this.GetMappedDvarValueOrDefaultAsync<int>("sv_maxclients", infoResponse: infoResponse, token: Manager.CancellationToken)).Value;
            var gametype = (await this.GetMappedDvarValueOrDefaultAsync<string>("g_gametype", "gametype", infoResponse, token: Manager.CancellationToken)).Value;
            var basepath = await this.GetMappedDvarValueOrDefaultAsync<string>("fs_basepath", token: Manager.CancellationToken);
            var basegame = await this.GetMappedDvarValueOrDefaultAsync<string>("fs_basegame", token: Manager.CancellationToken);
            var homepath = await this.GetMappedDvarValueOrDefaultAsync<string>("fs_homepath", token: Manager.CancellationToken);
            var game = await this.GetMappedDvarValueOrDefaultAsync<string>("fs_game", infoResponse: infoResponse, token: Manager.CancellationToken);
            var logfile = await this.GetMappedDvarValueOrDefaultAsync<string>("g_log", token: Manager.CancellationToken);
            var logsync = await this.GetMappedDvarValueOrDefaultAsync<int>("g_logsync", token: Manager.CancellationToken);
            var ip = await this.GetMappedDvarValueOrDefaultAsync<string>("net_ip", token: Manager.CancellationToken);
            var gamePassword = await this.GetMappedDvarValueOrDefaultAsync("g_password", overrideDefault: "", token: Manager.CancellationToken);
            var privateClients = await this.GetMappedDvarValueOrDefaultAsync("sv_privateClients", overrideDefault: 0,
                token: Manager.CancellationToken);

            if (Manager.GetApplicationSettings().Configuration().EnableCustomSayName)
            {
                await this.SetDvarAsync("sv_sayname", CustomSayName,
                    Manager.CancellationToken);
            }

            try
            {
                var website = await this.GetMappedDvarValueOrDefaultAsync<string>("_website", token: Manager.CancellationToken);

                // this occurs for games that don't give us anything back when
                // the dvar is not set
                if (string.IsNullOrWhiteSpace(website.Value))
                {
                    throw new DvarException("value is empty");
                }

                Website = website.Value;
            }

            catch (DvarException)
            {
                Website = loc["SERVER_WEBSITE_GENERIC"];
            }
            
            // todo: remove this once _website is weaned off
            if (string.IsNullOrEmpty(Manager.GetApplicationSettings().Configuration().ContactUri))
            {
                Manager.GetApplicationSettings().Configuration().ContactUri = Website;
            }
            
            var defaultConfig = _serviceProvider.GetRequiredService<DefaultSettings>();
            var gameMaps = defaultConfig?.Maps?.FirstOrDefault(map => map.Game == GameName);

            if (gameMaps != null)
            {
                Maps.Clear(); // this runs again when a server was offline the first time
                Maps.AddRange(gameMaps.Maps);
            }

            WorkingDirectory = basepath.Value;
            Hostname = hostname;
            MaxClients = maxplayers;
            FSGame = game.Value;
            Gametype = gametype;
            IP = ServerConfig.IPAddress;
            _reportedAddress = ip.Value;
            GamePassword = gamePassword.Value;
            PrivateClientSlots = privateClients.Value;
            
            UpdateMap(mapname);

            var logReader = Connection.CreateLogReader(EventParser);

            if (logReader is null && RconParser.CanGenerateLogPath && string.IsNullOrEmpty(ServerConfig.ManualLogPath))
            {
                if (logsync.Value == 0)
                {
                    await this.SetDvarAsync("g_logsync", 2, Manager.CancellationToken); // set to 2 for continous in other games, clamps to 1 for IW4
                }

                if (string.IsNullOrWhiteSpace(logfile.Value))
                {
                    logfile.Value = "games_mp.log";
                    await this.SetDvarAsync("g_log", logfile.Value, Manager.CancellationToken);
                }

                // this DVAR isn't set until the a map is loaded
                await this.SetDvarAsync("logfile", 2, Manager.CancellationToken);
            }

            CustomCallback = await ScriptLoaded();

            if (logReader is not null)
            {
                LogPath = "";
            }

            // they've manually specified the log path
            else if (!string.IsNullOrEmpty(ServerConfig.ManualLogPath) || !RconParser.CanGenerateLogPath)
            {
                LogPath = ServerConfig.ManualLogPath;

                if (string.IsNullOrEmpty(LogPath) && !RconParser.CanGenerateLogPath)
                {
                    throw new ServerException(loc["SERVER_ERROR_REQUIRES_PATH"].FormatExt(GameName.ToString()));
                }
            }

            else
            {
                var logInfo = new LogPathGeneratorInfo()
                {
                    BaseGameDirectory = basegame.Value,
                    BasePathDirectory = basepath.Value,
                    HomePathDirectory = homepath.Value,
                    GameDirectory = EventParser.Configuration.GameDirectory ?? "",
                    ModDirectory = game.Value ?? "",
                    LogFile = logfile.Value,
                    IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
                    IsOneLog = RconParser.IsOneLog
                };
                LogPath = GenerateLogPath(logInfo);
                ServerLogger.LogInformation("Game log information {@logInfo}", logInfo);

                if (!File.Exists(LogPath) && ServerConfig.GameLogServerUrl == null)
                {
                    Console.WriteLine(loc["SERVER_ERROR_DNE"].FormatExt(LogPath));
                    ServerLogger.LogCritical("Game log path does not exist {logPath}", LogPath);
                    throw new ServerException(loc["SERVER_ERROR_DNE"].FormatExt(LogPath));
                }
            }

            if (logReader is null)
            {
                ServerLogger.LogInformation("Generated game log path is {logPath}", LogPath);
                logReader = gameLogReaderFactory.CreateGameLogReader(
                    GenerateUriForLog(LogPath, ServerConfig.GameLogServerUrl?.AbsoluteUri), EventParser);
            }

            LogEvent?.Dispose(); // this runs again when a server was offline the first time
            LogEvent = new GameLogEventDetection(_serviceProvider.GetRequiredService<ILogger<GameLogEventDetection>>(),
                this, logReader);

            await _serverCache.InitializeAsync();
            _ = Task.Run(() => LogEvent.HandleLogAsync());

            _latencyMonitoringService = new ServerLatencyMonitoringService(this, _appConfig, ServerLogger);
            LatencyMetrics = _latencyMonitoringService.LatencyMetrics;
            _latencyMonitoringService.Start(Manager.CancellationToken);

            if (!Utilities.IsDevelopment)
            {
                Broadcast(loc["BROADCAST_ONLINE"]);
            }
        }

        public Uri[] GenerateUriForLog(string logPath, string gameLogServerUrl)
        {
            var logUri = new Uri(logPath, UriKind.Absolute);

            if (string.IsNullOrEmpty(gameLogServerUrl))
            {
                return new[] { logUri };
            }

            else
            {
                return new[] { new Uri(gameLogServerUrl), logUri };
            }
        }

        public static string GenerateLogPath(LogPathGeneratorInfo logInfo)
        {
            string logPath;
            var workingDirectory = logInfo.BasePathDirectory;
            
            bool IsValidGamePath (string path)
            {
                var baseGameIsDirectory = !string.IsNullOrWhiteSpace(path) &&
                                          path.IndexOfAny(Utilities.DirectorySeparatorChars) != -1;

                var baseGameIsRelative = path.FixDirectoryCharacters()
                    .Equals(logInfo.GameDirectory.FixDirectoryCharacters(), StringComparison.InvariantCultureIgnoreCase);

                return baseGameIsDirectory && !baseGameIsRelative;
            }

            // we want to see if base game is provided and it 'looks' like a directory
            if (IsValidGamePath(logInfo.HomePathDirectory))
            {
                workingDirectory = logInfo.HomePathDirectory;
            }
            
            else if (IsValidGamePath(logInfo.BaseGameDirectory))
            {
                workingDirectory = logInfo.BaseGameDirectory;
            }

            if (string.IsNullOrWhiteSpace(logInfo.ModDirectory) || logInfo.IsOneLog)
            {
                logPath = Path.Combine(workingDirectory, logInfo.GameDirectory, logInfo.LogFile);
            }

            else
            {
                logPath = Path.Combine(workingDirectory, logInfo.ModDirectory, logInfo.LogFile);
            }

            // fix wine drive name mangling
            if (!logInfo.IsWindows)
            {
                logPath = $"{Path.DirectorySeparatorChar}{Regex.Replace(logPath, @"[A-Z]:(\/|\\)", "")}";
            }

            return logPath.FixDirectoryCharacters();
        }

        public override async Task Warn(string reason, EFClient targetClient, EFClient targetOrigin)
        {
            // ensure player gets warned if command not performed on them in game
            var activeClient = Manager.FindActiveClient(targetClient);

            var newPenalty = new EFPenalty
            {
                Type = EFPenalty.PenaltyType.Warning,
                Expires = DateTime.UtcNow,
                Offender = targetClient,
                Punisher = targetOrigin,
                Offense = reason,
                Link = targetClient.AliasLink
            };

            ServerLogger.LogDebug("Creating warn penalty for {TargetClient}", targetClient.ToString());
            await newPenalty.TryCreatePenalty(Manager.GetPenaltyService(), ServerLogger);

            if (activeClient.IsIngame)
            {
                if (activeClient.Warnings >= 4)
                {
                    activeClient.Kick(loc["SERVER_WARNLIMT_REACHED"], Utilities.IW4MAdminClient(this));
                    return;
                }

                var message = loc["COMMANDS_WARNING_FORMAT_V2"]
                    .FormatExt(activeClient.Warnings, activeClient.Name, reason);
                activeClient.CurrentServer.Broadcast(message);
            }
            
            Manager.QueueEvent(new ClientPenaltyEvent
            {
                Client = targetClient,
                Penalty = newPenalty
            });
        }

        public override async Task Kick(string reason, EFClient targetClient, EFClient originClient, EFPenalty previousPenalty)
        {
            var activeClient = Manager.FindActiveClient(targetClient);

            var newPenalty = new EFPenalty
            {
                Type = EFPenalty.PenaltyType.Kick,
                Expires = DateTime.UtcNow,
                Offender = targetClient,
                Offense = reason,
                Punisher = originClient,
                Link = targetClient.AliasLink
            };

            ServerLogger.LogDebug("Creating kick penalty for {TargetClient}", targetClient.ToString());
            await newPenalty.TryCreatePenalty(Manager.GetPenaltyService(), ServerLogger);

            if (activeClient.IsIngame)
            {
                var gameEvent = new GameEvent
                {
                    Type = GameEvent.EventType.PreDisconnect,
                    Origin = activeClient,
                    Owner = this
                };

                Manager.AddEvent(gameEvent);

                ServerLogger.LogDebug("Executing tempban kick command for {ActiveClient}", activeClient.ToString());
                await activeClient.CurrentServer.Connection.KickAsync(activeClient,
                    _messageFormatter.BuildFormattedMessage(RconParser.Configuration, newPenalty, previousPenalty),
                    CancellationToken.None);
            }

            Manager.QueueEvent(new ClientPenaltyEvent
            {
                Client = targetClient,
                Penalty = newPenalty
            });
        }

        public override Task<string[]> ExecuteCommandAsync(string command, CancellationToken token = default) =>
            Utilities.ExecuteCommandAsync(this, command, token);

        public override Task SetDvarAsync(string name, object value, CancellationToken token = default) =>
            Utilities.SetDvarAsync(this, name, value, token);

        public override async Task TempBan(string reason, TimeSpan length, EFClient targetClient, EFClient originClient)
        {
            // ensure player gets kicked if command not performed on them in the same server
            var activeClient = Manager.FindActiveClient(targetClient);

            var newPenalty = new EFPenalty
            {
                Type = EFPenalty.PenaltyType.TempBan,
                Expires = DateTime.UtcNow + length,
                Offender = targetClient,
                Offense = reason,
                Punisher = originClient,
                Link = targetClient.AliasLink
            };

            ServerLogger.LogDebug("Creating tempban penalty for {TargetClient}", targetClient.ToString());
            await newPenalty.TryCreatePenalty(Manager.GetPenaltyService(), ServerLogger);
            
            foreach (var reports in Manager.GetServers().Select(server => server.Reports))
            {
                reports.RemoveAll(report => report.Target.ClientId == targetClient.ClientId);
            }

            if (activeClient.IsIngame)
            {
                ServerLogger.LogDebug("Executing tempban kick command for {ActiveClient}", activeClient.ToString());
                await activeClient.CurrentServer.Connection.KickAsync(activeClient,
                    _messageFormatter.BuildFormattedMessage(RconParser.Configuration, newPenalty),
                    CancellationToken.None);
            }
            
            Manager.QueueEvent(new ClientPenaltyEvent
            {
                Client = targetClient,
                Penalty = newPenalty
            });
        }

        public override async Task Ban(string reason, EFClient targetClient, EFClient originClient, bool isEvade = false)
        {
            // ensure player gets kicked if command not performed on them in the same server
            var activeClient = Manager.FindActiveClient(targetClient);

            var newPenalty = new EFPenalty
            {
                Type = EFPenalty.PenaltyType.Ban,
                Expires = null,
                Offender = targetClient,
                Offense = reason,
                Punisher = originClient,
                IsEvadedOffense = isEvade,
                Link = targetClient.AliasLink
            };

            ServerLogger.LogDebug("Creating ban penalty for {TargetClient}", targetClient.ToString());
            activeClient.SetLevel(Permission.Banned, originClient);
            await newPenalty.TryCreatePenalty(Manager.GetPenaltyService(), ServerLogger);

            foreach (var reports in Manager.GetServers().Select(server => server.Reports))
            {
                reports.RemoveAll(report => report.Target.ClientId == targetClient.ClientId);
            }

            if (activeClient.IsIngame)
            {
                ServerLogger.LogDebug("Attempting to kicking newly banned client {ActiveClient}", activeClient.ToString());
                await activeClient.CurrentServer.Connection.KickAsync(activeClient,
                    _messageFormatter.BuildFormattedMessage(RconParser.Configuration, newPenalty),
                    CancellationToken.None);
            }
            
            Manager.QueueEvent(new ClientPenaltyEvent
            {
                Client = targetClient,
                Penalty = newPenalty
            });
        }

        public override async Task Unban(string reason, EFClient targetClient, EFClient originClient)
        {
            var unbanPenalty = new EFPenalty
            {
                Type = EFPenalty.PenaltyType.Unban,
                Expires = DateTime.Now,
                Offender = targetClient,
                Offense = reason,
                Punisher = originClient,
                When = DateTime.UtcNow,
                Active = true,
                Link = targetClient.AliasLink
            };

            ServerLogger.LogDebug("Creating unban penalty for {targetClient}", targetClient.ToString());
            targetClient.SetLevel(Permission.User, originClient);
            await Manager.GetPenaltyService().RemoveActivePenalties(targetClient.AliasLink.AliasLinkId,
                targetClient.NetworkId, targetClient.GameName, targetClient.CurrentAlias?.IPAddress);
            await Manager.GetPenaltyService().Create(unbanPenalty);
            
            Manager.QueueEvent(new ClientPenaltyRevokeEvent
            {
                Client = targetClient,
                Penalty = unbanPenalty
            });
        }

        public override void InitializeTokens()
        {
            Manager.GetMessageTokens().Add(new MessageToken("TOTALPLAYERS", (Server s) => Task.Run(async () => (await Manager.GetClientService().GetTotalClientsAsync()).ToString())));
            Manager.GetMessageTokens().Add(new MessageToken("VERSION", (Server s) => Task.FromResult(Application.Program.Version.ToString())));
            Manager.GetMessageTokens().Add(new MessageToken("NEXTMAP", (Server s) => SharedLibraryCore.Commands.NextMapCommand.GetNextMap(s, _translationLookup)));
            Manager.GetMessageTokens().Add(new MessageToken("ADMINS", (Server s) => Task.FromResult(ListAdminsCommand.OnlineAdmins(s, _translationLookup))));
        }

        public override long LegacyDatabaseId => _cachedDatabaseServer?.ServerId ?? BuildLegacyDatabaseId();

        public override void Dispose()
        {
            LogEvent?.Dispose();
            _stateChecker?.Dispose();
            base.Dispose();
        }
    }
}
