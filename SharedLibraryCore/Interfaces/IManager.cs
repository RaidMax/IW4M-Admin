using System.Collections;
using System.Collections.Concurrent;
using Data.Models;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Events;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Services;

namespace SharedLibraryCore.Interfaces
{
    public interface IManager
    {
        IReadOnlyList<IManagerCommand> Commands { get; }

        /// <summary>
        ///     enumerates the registered plugin instances
        /// </summary>
        IEnumerable<IPlugin> Plugins { get; }

        IReadOnlyList<IRConParser> AdditionalRConParsers { get; }
        IReadOnlyList<IEventParser> AdditionalEventParsers { get; }
        IMiddlewareActionHandler MiddlewareActionHandler { get; }
        IList<Func<GameEvent, bool>> CommandInterceptors { get; }
        string Version { get; }
        ITokenAuthentication TokenAuthenticator { get; }
        string ExternalIPAddress { get; }
        CancellationToken CancellationToken { get; }
        bool IsRestartRequested { get; }
        bool IsRunning { get; }
        ConcurrentDictionary<long, GameEvent> ProcessingEvents { get; }
        Task Init();
        Task Start();
        Task Stop();
        Task Restart();

        [Obsolete]
        ILogger GetLogger(long serverId);

        IList<Server> GetServers();
        List<Server> Servers { get; }
        IList<MessageToken> GetMessageTokens();
        IList<EFClient> GetActiveClients();
        EFClient FindActiveClient(EFClient client);
        IConfigurationHandler<ApplicationConfiguration> GetApplicationSettings();
        ClientService GetClientService();
        PenaltyService GetPenaltyService();

        /// <summary>
        ///     provides a page list to add and remove from
        /// </summary>
        /// <returns></returns>
        IPageList GetPageList();

        /// <summary>
        ///     provides a method to execute database operations by name without exposing the
        ///     service level methods
        ///     todo: this could be made obsolete by creating a separate service library with more concrete definitions
        /// </summary>
        /// <param name="operationName"></param>
        /// <returns></returns>
        Task<IList<T>> ExecuteSharedDatabaseOperation<T>(string operationName);

        void RegisterSharedDatabaseOperation(Task<IList> operation, string operationName);

        /// <summary>
        ///     generates an rcon parser that can be configured by script plugins
        /// </summary>
        /// <param name="name">name of the RCon parser</param>
        /// <returns>new rcon parser instance</returns>
        IRConParser GenerateDynamicRConParser(string name);

        /// <summary>
        ///     Generates an event parser that can be configured by script plugins
        /// </summary>
        /// <param name="name">name of the event parser</param>
        /// <returns>new event parser instance</returns>
        IEventParser GenerateDynamicEventParser(string name);

        Task ExecuteEvent(GameEvent gameEvent);

        /// <summary>
        ///     queues an event for processing
        /// </summary>
        /// <param name="gameEvent">event to be processed</param>
        void AddEvent(GameEvent gameEvent);

        /// <summary>
        ///     queues an event for processing
        /// </summary>
        void QueueEvent(CoreEvent coreEvent);

        /// <summary>
        ///     adds an additional (script) command to the command list
        /// </summary>
        /// <param name="command"></param>
        void AddAdditionalCommand(IManagerCommand command);

        /// <summary>
        ///     removes a command by its name
        /// </summary>
        /// <param name="name">name of command</param>
        void RemoveCommandByName(string name);

        /// <summary>
        ///     event executed when event has finished executing
        /// </summary>
        event EventHandler<GameEvent> OnGameEventExecuted;

        IAlertManager AlertManager { get; }
        IInteractionRegistration InteractionRegistration { get; }
        
        /// <summary>
        ///     Adds a new server to the manager at runtime
        /// </summary>
        /// <param name="config">The server configuration</param>
        /// <param name="persistConfig">Whether to persist the configuration to file</param>
        /// <param name="token">Cancellation token</param>
        /// <returns>The server instance if successful, null otherwise</returns>
        Task<Server> AddServerAsync(ServerConfiguration config, bool persistConfig = true, CancellationToken token = default);

        /// <summary>
        ///     Adds a server at runtime that belongs to a plugin instead of the settings, so changes to those leave it
        ///     alone. If it cannot be reached yet, it is monitored as soon as it can be
        /// </summary>
        /// <param name="config">The server configuration, which is not saved</param>
        /// <param name="managedBy">Name of the plugin, see <see cref="Server.ManagedBy" /></param>
        /// <param name="token">Cancellation token</param>
        /// <returns>The server instance, null if it is monitored already or cannot be reached yet</returns>
        Task<Server> AddManagedServerAsync(ServerConfiguration config, string managedBy, CancellationToken token = default);
        
        /// <summary>
        ///     Removes a server from the manager at runtime
        /// </summary>
        /// <param name="serverId">The server endpoint identifier (IP:Port)</param>
        /// <param name="persistConfig">Whether to persist the configuration change to file</param>
        /// <param name="token">Cancellation token</param>
        /// <returns>True if server was removed successfully</returns>
        Task<bool> RemoveServerAsync(string serverId, bool persistConfig = false, CancellationToken token = default);
        IList<Func<Dictionary<int, List<EFMeta>>, long?, string, bool, Task>> CustomStatsMetrics { get; }

        // Premium plugins can replace typed top-stats DTO fields (Kills/Deaths/KDR)
        // for buckets where base EFClientStatistics figures don't represent the
        // bucket domain. CustomStatsMetrics only mutates the Razor-facing metric
        // dict — the typed fields back the JSON API, OG share image, and in-game
        // !topstats command, which would otherwise drift from the displayed
        // values. Invoked AFTER DTOs are built but BEFORE the metric-row loop
        // runs so the displayed metrics naturally pick up post-transform values.
        IList<Func<IList<ITopStatsMutable>, long?, string, Task>> CustomTopStatsTransformers { get; }
    }
}
