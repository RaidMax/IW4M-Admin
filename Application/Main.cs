using IW4MAdmin.Application.API.Master;
using IW4MAdmin.Application.EventParsers;
using IW4MAdmin.Application.Factories;
using IW4MAdmin.Application.Meta;
using IW4MAdmin.Application.Migration;
using IW4MAdmin.Application.Misc;
using Microsoft.Extensions.DependencyInjection;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Dtos.Meta.Responses;
using SharedLibraryCore.Exceptions;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Plugins;
using SharedLibraryCore.QueryHelper;
using SharedLibraryCore.Repositories;
using SharedLibraryCore.Services;
using Stats.Dtos;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Data.Helpers;
using Integrations.Source.Extensions;
using IW4MAdmin.Application.Alerts;
using IW4MAdmin.Application.Extensions;
using IW4MAdmin.Application.IO;
using IW4MAdmin.Application.Localization;
using IW4MAdmin.Application.Plugin;
using IW4MAdmin.Application.Plugin.CSharpScript;
using IW4MAdmin.Application.Plugin.Script;
using IW4MAdmin.Application.QueryHelpers;
using Microsoft.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using IW4MAdmin.Plugins.Stats.Client.Abstractions;
using IW4MAdmin.Plugins.Stats.Client;
using Microsoft.Extensions.Hosting;
#if DEBUG
using PluginDebugReference;
#endif
using Refit;
using SharedLibraryCore.Interfaces.Events;
using Stats.Client.Abstractions;
using Stats.Client;
using Stats.Config;
using WebfrontCore.Core.QueryHelpers.Models;

namespace IW4MAdmin.Application
{
    public class Program
    {
        public static BuildNumber Version { get; } = BuildNumber.Parse(Utilities.GetVersionAsString());
        private static ApplicationManager _serverManager;
        private static Task _applicationTask;
        private static IServiceProvider _serviceProvider;

        private static readonly Lock Lock = new();
        private static bool _isExiting;

        // TODO: Temporary shim for Dragonfruit removal.
        public static async Task Main()
        {
            await Main(false, 25, 25);
        }

        /// <summary>
        /// entrypoint of the application
        /// </summary>
        /// <returns></returns>
        public static async Task Main(bool noConfirm = false, int? maxConcurrentRequests = 25,
            int? requestQueueLimit = 25)
        {
            AppDomain.CurrentDomain.SetData("DataDirectory", Utilities.OperatingDirectory);
            Directory.SetCurrentDirectory(Utilities.OperatingDirectory);
            AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
            {
                var libraryName = eventArgs.Name.Split(",").First();

                var overrides = new[] { nameof(SharedLibraryCore), nameof(Stats) };
                if (!overrides.Contains(libraryName))
                {
                    return AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(asm => asm.FullName == eventArgs.Name);
                }

                // added to be a bit more permissive with plugin references
                return AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(asm => asm.FullName?.StartsWith(libraryName) ?? false);
            };

            if (noConfirm)
            {
                AppContext.SetSwitch("NoConfirmPrompt", true);
            }

            Environment.SetEnvironmentVariable("MaxConcurrentRequests",
                (maxConcurrentRequests * Environment.ProcessorCount).ToString());
            Environment.SetEnvironmentVariable("RequestQueueLimit", requestQueueLimit.ToString());

            Console.OutputEncoding = Encoding.UTF8;
            Console.ForegroundColor = ConsoleColor.Gray;

            Console.CancelKeyPress += OnCancelKey;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            // from "docker stop" or a closed console. Since .NET 10 they end the process without ProcessExit
            using var onTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);
            using var onHangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnTerminate);
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            Console.WriteLine("=====================================================");
            Console.WriteLine(" IW4MAdmin");
            Console.WriteLine(" by RaidMax ");
            Console.WriteLine($" Version {Utilities.GetVersionAsString()}");
            Console.WriteLine("=====================================================");

            Console.ForegroundColor = ConsoleColor.Gray;

            await LaunchAsync();
        }


        /// <summary>
        /// A single, thread-safe method to perform the application shutdown.
        /// It's designed to be idempotent (safe to call multiple times).
        /// </summary>
        private static async Task PerformShutdownAsync()
        {
            var shouldShutdown = false;

            lock (Lock)
            {
                if (!_isExiting)
                {
                    _isExiting = true;
                    shouldShutdown = true;
                }
            }

            if (!shouldShutdown)
            {
                return;
            }

            Utilities.DefaultLogger.LogInformation("Shutdown signal received. Stopping application manager...");

            if (_serverManager is not null)
            {
                await _serverManager.Stop();
            }

            if (_applicationTask is not null)
            {
                await _applicationTask;
            }
        }

        /// <summary>
        /// Handles Ctrl+C (SIGINT). We can prevent the process from exiting immediately
        /// to perform a graceful, asynchronous shutdown.
        /// </summary>
        private static async void OnCancelKey(object sender, ConsoleCancelEventArgs e)
        {
            Utilities.DefaultLogger.LogDebug(
                "SIGINT received (via Console.CancelKeyPress), performing asynchronous shutdown");
            // Prevent the OS from terminating the process, allowing our cleanup to run.
            e.Cancel = true;
            await PerformShutdownAsync();
        }

        /// <summary>The process ends when this returns, so it waits for the shutdown</summary>
        private static void OnTerminate(PosixSignalContext context)
        {
            Utilities.DefaultLogger.LogDebug("{Signal} received, performing synchronous shutdown", context.Signal);
            PerformShutdownAsync().GetAwaiter().GetResult();
        }

        /// <summary>
        /// A fallback handler for other process exit scenarios.
        /// The process is already terminating, so we must run cleanup synchronously.
        /// </summary>
        private static void OnProcessExit(object sender, EventArgs e)
        {
            Utilities.DefaultLogger.LogDebug("ProcessExit event received, performing synchronous shutdown");
            PerformShutdownAsync().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Last-resort handler for an exception that escaped to a background/thread-pool thread —
        /// typically a plugin <c>async void</c> handler or an unguarded fire-and-forget. The runtime
        /// terminates the process after this returns (<see cref="UnhandledExceptionEventArgs.IsTerminating"/>
        /// is set and there is no API to mark it handled), so we cannot recover. We can, however,
        /// persist it to the IW4MAdmin log instead of losing it to stdout/stderr — which is gone the
        /// moment a container is recreated. The Serilog file sink writes synchronously, so the entry
        /// reaches disk before teardown.
        /// </summary>
        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var exception = e.ExceptionObject as Exception;
            Utilities.DefaultLogger?.LogCritical(exception,
                "Unhandled exception escaped to the runtime (terminating: {IsTerminating}). This is almost " +
                "always a plugin throwing on a background thread, which IW4MAdmin cannot catch or recover from",
                e.IsTerminating);

            // belt-and-braces: the process is dying; make sure it also lands on stderr in case the
            // logger was not yet initialised (very early startup)
            Console.Error.WriteLine($"[FATAL] Unhandled exception: {exception}");
        }

        // Rollup state for the benign Blazor circuit-teardown race (#62718): per-event detail is logged
        // at Debug, and a periodic Information summary preserves a spike signal without per-event noise.
        private static int _blazorTeardownFaultCount;
        private static DateTime _lastTeardownSummaryUtc = DateTime.UtcNow;
        private static readonly object TeardownSummaryLock = new();
        private static readonly TimeSpan TeardownSummaryInterval = TimeSpan.FromMinutes(5);

        /// <summary>
        /// True when an unobserved task fault is the known-benign Blazor Server circuit-teardown race
        /// (dotnet/aspnetcore#62718): a circuit aborted mid-render (tab refresh/close) so a disposed-scope
        /// property injection or a null render-tree frame throws. Framework-caught, no functional impact.
        /// Identified by every inner being ObjectDisposed/NullReference thrown by framework code (the two
        /// known shapes: DI scope disposed during component property injection, and a null frame in
        /// RenderTreeDiffBuilder) on a Blazor renderer stack. A fault thrown by plugin or host component
        /// code also runs on the renderer's stack, so the throwing frame must itself be framework-owned.
        /// </summary>
        private static bool IsBlazorRenderTeardownNoise(AggregateException aggregate)
        {
            var inners = aggregate.Flatten().InnerExceptions;
            return inners.Count > 0 && inners.All(ex =>
                ex is ObjectDisposedException or NullReferenceException &&
                (ex.StackTrace?.Contains("Microsoft.AspNetCore.Components", StringComparison.Ordinal) ?? false) &&
                IsThrownByFrameworkCode(ex.StackTrace));
        }

        /// <summary>
        /// True when the first stack frame outside the BCL (System.*, e.g. ObjectDisposedException.ThrowIf)
        /// belongs to Microsoft.* framework code rather than plugin or host code.
        /// </summary>
        private static bool IsThrownByFrameworkCode(string stackTrace)
        {
            foreach (var line in stackTrace.Split('\n'))
            {
                var frame = line.Trim();

                if (!frame.StartsWith("at ", StringComparison.Ordinal))
                {
                    continue;
                }

                frame = frame[3..];

                if (frame.StartsWith("System.", StringComparison.Ordinal))
                {
                    continue;
                }

                return frame.StartsWith("Microsoft.", StringComparison.Ordinal);
            }

            return false;
        }

        /// <summary>
        /// Handler for a faulted <see cref="Task"/> that was never awaited/observed. Since .NET Core
        /// these no longer terminate the process, so without this they vanish silently — usually a
        /// plugin fire-and-forget bug. We log it and mark it observed so the behaviour stays explicit.
        /// The benign Blazor circuit-teardown race (#62718) is split off to Warning so it does not
        /// masquerade as an error among genuine plugin faults.
        /// </summary>
        private static void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            if (IsBlazorRenderTeardownNoise(e.Exception))
            {
                e.SetObserved();

                // Per-event detail stays at Debug (silent in normal logs, full stack when Debug is on).
                Utilities.DefaultLogger?.LogDebug(e.Exception,
                    "Blazor circuit-teardown task fault (benign framework race #62718); marked observed");

                // Periodic Information rollup so a sudden spike (a real regression thrashing circuits)
                // is still visible without per-event noise. Flushed by the next fault past the window.
                var count = 0;
                var emit = false;
                var window = TimeSpan.Zero;
                lock (TeardownSummaryLock)
                {
                    _blazorTeardownFaultCount++;
                    var now = DateTime.UtcNow;
                    if (now - _lastTeardownSummaryUtc >= TeardownSummaryInterval)
                    {
                        count = _blazorTeardownFaultCount;
                        window = now - _lastTeardownSummaryUtc;
                        _blazorTeardownFaultCount = 0;
                        _lastTeardownSummaryUtc = now;
                        emit = true;
                    }
                }

                if (emit)
                {
                    Utilities.DefaultLogger?.LogInformation(
                        "Caught {Count} benign Blazor circuit-teardown faults (#62718) in the last {Minutes:F0}m; all marked observed",
                        count, window.TotalMinutes);
                }

                return;
            }

            Utilities.DefaultLogger?.LogError(e.Exception,
                "Unobserved task exception (likely a plugin fire-and-forget that faulted); marking observed");
            e.SetObserved();
        }

        /// <summary>
        /// task that initializes application and starts the application monitoring and runtime tasks
        /// </summary>
        /// <returns></returns>
        private static async Task LaunchAsync()
        {
            restart:
            ITranslationLookup translationLookup = null;
            var logger = BuildDefaultLogger<Program>(new ApplicationConfiguration());
            Utilities.DefaultLogger = logger;
            logger.LogInformation("Begin IW4MAdmin startup. Version is {Version}", Version);

#if DEBUG
            StrongReferencesLoader.Load();
#endif

            try
            {
                // do any needed housekeeping file/folder migrations
                ConfigurationMigration.CheckDirectories();
                ConfigurationMigration.RemoveObsoletePlugins20210322();
                ConfigurationMigration.MigrateJsToCsPlugins();
                ConfigurationMigration.MigrateDllToBundlePlugins();

                logger.LogDebug("Configuring services...");

                var configHandler = new BaseConfigurationHandler<ApplicationConfiguration>("IW4MAdminSettings");
                await configHandler.BuildAsync();
                var config = configHandler.Configuration() ?? new ApplicationConfiguration();
                _serviceProvider = WebfrontCore.Program.InitializeServices(ConfigureServices, config);
#pragma warning restore CS0618 // Type or member is obsolete

                _serverManager = (ApplicationManager)_serviceProvider.GetRequiredService<IManager>();
                translationLookup = _serviceProvider.GetRequiredService<ITranslationLookup>();

                // Start C# script plugin service host for hot reload support
                var csPluginHost = _serviceProvider.GetRequiredService<ICsPluginServiceHost>();
                await csPluginHost.StartAsync(_serverManager.CancellationToken);

                await _serverManager.Init();
                
                _applicationTask = RunApplicationTasksAsync(logger, _serverManager, _serviceProvider);

                await _applicationTask;
                logger.LogInformation("Shutdown completed successfully");
            }

            catch (Exception e)
            {
                var failMessage = translationLookup == null
                    ? "Failed to initialize IW4MAdmin"
                    : translationLookup["MANAGER_INIT_FAIL"];

                logger.LogCritical(e, "Failed to initialize IW4MAdmin");
                Console.WriteLine(failMessage);

                while (e.InnerException != null)
                {
                    e = e.InnerException;
                }

                if (e is ConfigurationException configException)
                {
                    Console.WriteLine("{{fileName}} contains an error."
                        .FormatExt(Path.GetFileName(configException.ConfigurationFileName)));

                    foreach (var error in configException.Errors)
                    {
                        Console.WriteLine(error);
                    }
                }

                else
                {
                    Console.WriteLine(e.Message);
                }

                if (_serverManager is not null)
                {
                    await _serverManager.Stop();
                }

                return;
            }

            if (_serverManager.IsRestartRequested)
            {
                await _serverManager.WaitForRestartAsync();

                lock (Lock)
                {
                    _isExiting = true; // already shut down, so leaving the process has nothing left to do
                }

                logger.LogInformation("Restarting");
                ProcessRestart.TryRestart(logger);

                lock (Lock)
                {
                    _isExiting = false;
                }

                goto restart;
            }
        }

        /// <summary>
        /// runs the core application tasks
        /// </summary>
        /// <returns></returns>
        private static Task RunApplicationTasksAsync(ILogger logger, ApplicationManager applicationManager,
            IServiceProvider serviceProvider)
        {
            var collectionService = serviceProvider.GetRequiredService<IServerDataCollector>();
            var versionChecker = serviceProvider.GetRequiredService<IMasterCommunication>();
            var masterCommunicator = serviceProvider.GetRequiredService<IMasterCommunication>();
            var webfrontLifetime = serviceProvider.GetRequiredService<IHostApplicationLifetime>();
            using var onWebfrontErrored = new ManualResetEventSlim();

            var webfrontTask = _serverManager.GetApplicationSettings().Configuration().Webfront.Enabled
                ? WebfrontCore.Program.GetWebHostTask(_serverManager.CancellationToken).ContinueWith(continuation =>
                {
                    if (!continuation.IsFaulted)
                    {
                        return;
                    }

                    logger.LogCritical("Unable to start webfront task. {Message}",
                        continuation.Exception?.InnerException?.Message);

                    logger.LogDebug(continuation.Exception, "Unable to start webfront task");

                    onWebfrontErrored.Set();
                })
                : Task.CompletedTask;

            if (_serverManager.GetApplicationSettings().Configuration().Webfront.Enabled)
            {
                try
                {
                    onWebfrontErrored.Wait(webfrontLifetime.ApplicationStarted);
                }
                catch
                {
                    // ignored when webfront successfully starts
                }

                if (onWebfrontErrored.IsSet)
                {
                    return Task.CompletedTask;
                }
            }

            // we want to run this one on a manual thread instead of letting the thread pool handle it,
            // because we can't exit early from waiting on console input, and it prevents us from restarting
            async void ReadInput() => await ReadConsoleInput(logger);

            var inputThread = new Thread(ReadInput) { IsBackground = true };
            inputThread.Start();

            var tasks = new[]
            {
                applicationManager.Start(),
                versionChecker.CheckVersion(),
                webfrontTask,
                masterCommunicator.RunUploadStatus(_serverManager.CancellationToken),
                collectionService.BeginCollectionAsync(cancellationToken: _serverManager.CancellationToken)
            };

            logger.LogDebug("Starting webfront and input tasks");
            return Task.WhenAll(tasks);
        }

        /// <summary>
        /// reads input from the console and executes entered commands on the default server
        /// </summary>
        /// <returns></returns>
        private static async Task ReadConsoleInput(ILogger logger)
        {
            if (Console.IsInputRedirected)
            {
                logger.LogInformation("Disabling console input as it has been redirected");
                return;
            }

            EFClient origin = null;

            try
            {
                while (!_serverManager.CancellationToken.IsCancellationRequested)
                {
                    if (!_serverManager.IsInitialized)
                    {
                        await Task.Delay(1000);
                        continue;
                    }

                    var readLineTask = Task.Run(() => Console.In.ReadLineAsync());
                    var completedTask = await Task.WhenAny(readLineTask,
                        Task.Delay(Timeout.Infinite, _serverManager.CancellationToken));
                    if (completedTask != readLineTask)
                    {
                        return;
                    }

                    var lastCommand = await readLineTask;
                    if (lastCommand == null)
                    {
                        continue;
                    }

                    if (!lastCommand.Any())
                    {
                        continue;
                    }

                    var gameEvent = new GameEvent
                    {
                        Type = GameEvent.EventType.Command,
                        Data = lastCommand,
                        Origin = origin ??= Utilities.IW4MAdminClient(_serverManager.Servers.FirstOrDefault()),
                        Owner = _serverManager.Servers[0]
                    };

                    _serverManager.AddEvent(gameEvent);
                    await gameEvent.WaitAsync(Utilities.DefaultCommandTimeout, _serverManager.CancellationToken);
                    Console.Write('>');
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static IServiceCollection HandlePluginRegistration(ApplicationConfiguration appConfig,
            IServiceCollection serviceCollection,
            IMasterApi masterApi)
        {
            var defaultLogger = BuildDefaultLogger<Program>(appConfig);
            var pluginServiceProvider = new ServiceCollection()
                .AddBaseLogger(appConfig)
                .AddSingleton(appConfig)
                .AddSingleton(masterApi)
                .AddSingleton<IRemoteAssemblyHandler, RemoteAssemblyHandler>()
                .AddSingleton<IPluginBundleLoader>(_ => PluginBundleLoader.Shared)
                .AddSingleton<IPluginImporter, PluginImporter>()
                .BuildServiceProvider();

            var pluginImporter = pluginServiceProvider.GetRequiredService<IPluginImporter>();

            // register the SAME importer instance the discovery pass runs on, so the web host — and the
            // WebfrontCore startup that resolves it — get the importer that already holds the distilled
            // plugin-assembly list (for registering plugin MVC parts + Blazor components) without a second pass.
            serviceCollection.AddSingleton<IPluginImporter>(pluginImporter);

            // we need to register the rest client with regular collection
            serviceCollection.AddSingleton(masterApi);

            // register the native commands
            foreach (var commandType in typeof(SharedLibraryCore.Commands.QuitCommand).Assembly.GetTypes()
                         .Concat(typeof(Program).Assembly.GetTypes()
                             .Where(type => type.Namespace?.StartsWith("IW4MAdmin.Application.Commands") ?? false))
                         .Where(command => command.BaseType == typeof(Command)))
            {
                defaultLogger.LogDebug("Registered native command type {Name}", commandType.Name);
                serviceCollection.AddSingleton(typeof(IManagerCommand), commandType);
            }

            // register the plugin implementations
            var (plugins, commands, configurations) = pluginImporter.DiscoverAssemblyPluginImplementations();
            var rejectedAssemblies = RegisterPluginImplementations(serviceCollection, plugins, commands,
                configurations, defaultLogger);

            var scriptPlugins = pluginImporter.DiscoverScriptPlugins();

            foreach (var scriptPlugin in scriptPlugins)
            {
                serviceCollection.AddSingleton(scriptPlugin.Item1, sp =>
                    sp.GetRequiredService<IScriptPluginFactory>()
                        .CreateScriptPlugin(scriptPlugin.Item1, scriptPlugin.Item2));
            }

            // register any eventable types
            foreach (var assemblyType in typeof(Program).Assembly.GetTypes()
                         .Where(asmType => typeof(IRegisterEvent).IsAssignableFrom(asmType))
                         .Union(plugins.Select(pluginType => pluginType.Assembly).Distinct()
                             .Where(assembly => !rejectedAssemblies.Contains(assembly))
                             .SelectMany(PluginApiCompatibility.GetLoadableTypes)
                             .Where(asmType => typeof(IRegisterEvent).IsAssignableFrom(asmType))))
            {
                var instance = Activator.CreateInstance(assemblyType) as IRegisterEvent;
                serviceCollection.AddSingleton(instance);
            }

            return serviceCollection;
        }

        /// <summary>
        /// registers the discovered plugin, command and configuration types. A plugin whose registration
        /// fails is replaced by an inert placeholder, and its commands and configurations are left out
        /// so services it never registered can't stop the host from starting.
        /// </summary>
        /// <returns>the assemblies of plugins that could not be registered</returns>
        private static HashSet<Assembly> RegisterPluginImplementations(IServiceCollection serviceCollection,
            IEnumerable<Type> plugins, IEnumerable<Type> commands, IEnumerable<Type> configurations,
            ILogger defaultLogger)
        {
            // plugin assemblies whose registration failed: their commands, configurations and event
            // types are left out too, since they depend on services the plugin never registered and
            // would otherwise fail when the command list is first resolved, taking the host down
            var rejectedAssemblies = new HashSet<Assembly>();

            foreach (var pluginType in plugins)
            {
                var isV2 = pluginType.GetInterface(nameof(IPluginV2), false) != null;

                defaultLogger.LogDebug("Registering plugin type {Name}", pluginType.FullName);

                // registrations from here on belong to this plugin, so a failed registration can be undone
                var registrationStart = serviceCollection.Count;

                // Instantiate through a guarded factory: a plugin compiled against newer
                // API can load fine here yet throw at construction (e.g. a ctor body call
                // or a member typed with a missing type, neither of which fails at type
                // load). Because IEnumerable<IPluginV2> is resolved in bulk, one such throw
                // would otherwise take down the whole host. Soft-fail to an inert
                // placeholder and tell the user once instead.
                var localPluginType = pluginType;
                serviceCollection.AddSingleton(!isV2 ? typeof(IPlugin) : typeof(IPluginV2), sp =>
                {
                    try
                    {
                        return ActivatorUtilities.CreateInstance(sp, localPluginType);
                    }
                    catch (Exception ex) when (PluginApiCompatibility.IsMissingApiException(ex))
                    {
                        // identify by assembly (the recognizable plugin/DLL name) rather than the
                        // bare class name, which is usually just "Plugin"
                        var pluginName = localPluginType.Assembly.GetName().Name;
                        PluginApiCompatibility.NotifyNewerApiRequired(localPluginType.Assembly, pluginName);
                        return new UnavailablePlugin(pluginName);
                    }
                });

                try
                {
                    var registrationMethod = pluginType.GetMethod(nameof(IPluginV2.RegisterDependencies));
                    registrationMethod?.Invoke(null, [serviceCollection]);
                }
                catch (Exception ex) when (PluginApiCompatibility.IsMissingApiException(ex))
                {
                    PluginApiCompatibility.NotifyNewerApiRequired(pluginType.Assembly,
                        pluginType.Assembly.GetName().Name);
                    RejectPlugin(pluginType, isV2, registrationStart);
                }
                catch (Exception ex)
                {
                    defaultLogger.LogError(ex, "Could not register plugin of type {Type}", pluginType.Name);
                    RejectPlugin(pluginType, isV2, registrationStart);
                }
            }

            void RejectPlugin(Type pluginType, bool isV2, int registrationStart)
            {
                // drop the plugin and whatever it registered before failing, keeping an inert placeholder
                for (var index = serviceCollection.Count - 1; index >= registrationStart; index--)
                {
                    serviceCollection.RemoveAt(index);
                }

                serviceCollection.AddSingleton(!isV2 ? typeof(IPlugin) : typeof(IPluginV2),
                    new UnavailablePlugin(pluginType.Assembly.GetName().Name));
                rejectedAssemblies.Add(pluginType.Assembly);
            }

            bool IsFromRejectedPlugin(Type type)
            {
                if (!rejectedAssemblies.Contains(type.Assembly))
                {
                    return false;
                }

                defaultLogger.LogDebug("Skipping {Type} from unavailable plugin {Plugin}", type.FullName,
                    type.Assembly.GetName().Name);
                return true;
            }

            commands = commands.Where(commandType => !IsFromRejectedPlugin(commandType)).ToList();
            configurations = configurations.Where(configurationType => !IsFromRejectedPlugin(configurationType))
                .ToList();

            // register the plugin commands
            foreach (var commandType in commands)
            {
                defaultLogger.LogDebug("Registered plugin command type {Name}", commandType.FullName);
                serviceCollection.AddSingleton(typeof(IManagerCommand), commandType);
            }

            foreach (var configurationType in configurations)
            {
                defaultLogger.LogDebug("Registered plugin config type {Name}", configurationType.Name);
                var configInstance = (IBaseConfiguration)Activator.CreateInstance(configurationType);
                var handlerType = typeof(BaseConfigurationHandler<>).MakeGenericType(configurationType);
                var handlerInstance = Activator.CreateInstance(handlerType, configInstance.Name());
                var genericInterfaceType = typeof(IConfigurationHandler<>).MakeGenericType(configurationType);

                serviceCollection.AddSingleton(genericInterfaceType, handlerInstance);
            }

            return rejectedAssemblies;
        }

        /// <summary>
        /// Configures the dependency injection services
        /// </summary>
        private static void ConfigureServices(IServiceCollection serviceCollection)
        {
            // todo: this is a quick fix
            AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

            serviceCollection.AddConfiguration<ApplicationConfiguration>("IW4MAdminSettings")
                .AddConfiguration<DefaultSettings>()
                .AddConfiguration<CommandConfiguration>()
                .AddConfiguration<StatsConfiguration>("StatsPluginSettings");

            // for legacy purposes. update at some point
            var appConfigHandler = new BaseConfigurationHandler<ApplicationConfiguration>("IW4MAdminSettings");
            appConfigHandler.BuildAsync().GetAwaiter().GetResult();
            var commandConfigHandler = new BaseConfigurationHandler<CommandConfiguration>("CommandConfiguration");
            commandConfigHandler.BuildAsync().GetAwaiter().GetResult();
            ConfigurationMigration.ClearGameInterfaceGames20261229(commandConfigHandler.Configuration());

            if (appConfigHandler.Configuration()?.MasterUrl == new Uri("http://api.raidmax.org:5000"))
            {
                appConfigHandler.Configuration().MasterUrl = new ApplicationConfiguration().MasterUrl;
            }

            var appConfig = appConfigHandler.Configuration();
            var masterUri = Utilities.IsDevelopment
                ? new Uri("http://127.0.0.0:8080")
                : appConfig?.MasterUrl ?? new ApplicationConfiguration().MasterUrl;
            var httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
            {
                BaseAddress = masterUri,
                Timeout = Utilities.IsDevelopment ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(15)
            };
            var masterRestClient = RestService.For<IMasterApi>(httpClient);
            var translationLookup = Configure.Initialize(Utilities.DefaultLogger, masterRestClient, appConfig);

            if (appConfig == null)
            {
                appConfig = (ApplicationConfiguration)new ApplicationConfiguration().Generate();
                appConfigHandler.Set(appConfig);
                appConfigHandler.Save().GetAwaiter().GetResult();
            }

            // register override level names
            foreach (var (key, value) in appConfig.OverridePermissionLevelNames)
            {
                Utilities.PermissionLevelOverrides.TryAdd(key, value);
            }

            // build the dependency list
            serviceCollection
                .AddBaseLogger(appConfig)
                .AddSingleton((IConfigurationHandler<ApplicationConfiguration>)appConfigHandler)
                .AddSingleton<IConfigurationHandler<CommandConfiguration>>(commandConfigHandler)
                .AddSingleton(serviceProvider =>
                    serviceProvider.GetRequiredService<IConfigurationHandler<CommandConfiguration>>()
                        .Configuration() ?? new CommandConfiguration())
                // IPluginImporter is registered as the discovery instance in HandlePluginRegistration (so the
                // webfront resolves the importer that already ran discovery); no type registration here.
                .AddSingleton<IMiddlewareActionHandler, MiddlewareActionHandler>()
                .AddSingleton<IRConConnectionFactory, RConConnectionFactory>()
                .AddSingleton<IGameServerInstanceFactory, GameServerInstanceFactory>()
                .AddSingleton<IConfigurationHandlerFactory, ConfigurationHandlerFactory>()
                .AddSingleton<IParserRegexFactory, ParserRegexFactory>()
                .AddSingleton<IDatabaseContextFactory, DatabaseContextFactory>()
                .AddSingleton<IGameLogReaderFactory, GameLogReaderFactory>()
                .AddSingleton<IScriptCommandFactory, ScriptCommandFactory>()
                .AddSingleton<IAuditInformationRepository, AuditInformationRepository>()
                .AddSingleton<IEntityService<EFClient>, ClientService>()
#pragma warning disable CS0618
                .AddSingleton<IMetaService, MetaService>()
#pragma warning restore CS0618
                .AddSingleton<IMetaServiceV2, MetaServiceV2>()
                .AddSingleton<ClientService>()
                .AddSingleton<PenaltyService>()
                .AddSingleton<IAnnouncementService, AnnouncementService>()
                .AddSingleton<ChangeHistoryService>()
                .AddSingleton<IMetaRegistration, MetaRegistration>()
                .AddSingleton<IScriptPluginServiceResolver, ScriptPluginServiceResolver>()
                .AddSingleton<IResourceQueryHelper<ClientPaginationRequest, ReceivedPenaltyResponse>,
                    ReceivedPenaltyResourceQueryHelper>()
                .AddSingleton<IResourceQueryHelper<ClientPaginationRequest, AdministeredPenaltyResponse>,
                    AdministeredPenaltyResourceQueryHelper>()
                .AddSingleton<IResourceQueryHelper<ClientPaginationRequest, UpdatedAliasResponse>,
                    UpdatedAliasResourceQueryHelper>()
                .AddSingleton<IResourceQueryHelper<ChatSearchQuery, MessageResponse>, ChatResourceQueryHelper>()
                .AddSingleton<IResourceQueryHelper<ClientPaginationRequest, ConnectionHistoryResponse>,
                    ConnectionsResourceQueryHelper>()
                .AddSingleton<IResourceQueryHelper<ClientPaginationRequest, PermissionLevelChangedResponse>,
                    PermissionLevelChangedResourceQueryHelper>()
                .AddSingleton<IResourceQueryHelper<ClientResourceRequest, ClientResourceResponse>,
                    ClientResourceQueryHelper>()
                .AddSingleton<IResourceQueryHelper<ChatSearchQuery, MessageResponse>, ChatResourceQueryHelper>()
                .AddTransient<IParserPatternMatcher, ParserPatternMatcher>()
                .AddSingleton<IRemoteAssemblyHandler, RemoteAssemblyHandler>()
                .AddSingleton<IPluginAssetStorage>(_ => InMemoryPluginAssetStorage.Shared)
                .AddSingleton<IPluginBundleLoader>(_ => PluginBundleLoader.Shared)
                .AddSingleton<IMasterCommunication, MasterCommunication>()
                .AddSingleton<IManager, ApplicationManager>()
#pragma warning disable CS0612
                .AddSingleton<SharedLibraryCore.Interfaces.ILogger, Logger>()
#pragma warning restore CS0612
                .AddSingleton<IClientNoticeMessageFormatter, ClientNoticeMessageFormatter>()
                .AddSingleton<IClientStatisticCalculator, HitCalculator>()
                .AddSingleton<IServerDistributionCalculator, ServerDistributionCalculator>()
                .AddSingleton<IWeaponNameParser, WeaponNameParser>()
                .AddSingleton<IHitInfoBuilder, HitInfoBuilder>()
                .AddSingleton(typeof(ILookupCache<>), typeof(LookupCache<>))
                .AddSingleton(typeof(IDataValueCache<,>), typeof(DataValueCache<,>))
                .AddSingleton<IServerDataViewer, ServerDataViewer>()
                .AddSingleton<IServerDataCollector, ServerDataCollector>()
                .AddTransient<IServerStateChecker, ServerStateChecker>()
                .AddTransient<ProxiedPlayers>()
                .AddSingleton<IGeoLocationService>(serviceProvider =>
                    new GeoLocationService(Path.Join(".", "Resources", "GeoLite2-Country.mmdb"),
                        serviceProvider.GetRequiredService<IMasterApi>(),
                        serviceProvider.GetRequiredService<ApplicationConfiguration>(),
                        serviceProvider.GetRequiredService<ILogger<GeoLocationService>>()))
                .AddSingleton<IAlertManager, AlertManager>()
#pragma warning disable CS0618
                .AddTransient<IScriptPluginTimerHelper, ScriptPluginTimerHelper>()
#pragma warning restore CS0618
                .AddSingleton<IInteractionRegistration, InteractionRegistration>()
                .AddSingleton<IRemoteCommandService, RemoteCommandService>()
                .AddSingleton(TimeProvider.System)
                .AddSingleton<IServerNetworks, ServerNetworks>()
                .AddSingleton(new ConfigurationWatcher())
                .AddSingleton(typeof(IConfigurationHandlerV2<>), typeof(BaseConfigurationHandlerV2<>))
                .AddSingleton(typeof(IPluginDataStore<>), typeof(PluginDataStore<>))
                .AddSingleton<IScriptPluginFactory, ScriptPluginFactory>()
                .AddSingleton<CsPluginCompiler>()
                .AddSingleton<CsPluginFileWatcher>()
                .AddSingleton<CsPluginCommandRegistrar>()
                .AddSingleton<ICsPluginServiceHost, CsPluginServiceHost>()
                .AddSingleton(typeof(INamedComponentRegistry<>), typeof(NamedComponentRegistry<>))
                .AddSingleton(new RootServiceDescriptors(serviceCollection))
                .AddSingleton<IGameScriptEventFactory, GameScriptEventFactory>()
                .AddSingleton<IGameScriptEvent, SharedLibraryCore.Events.Game.LatencyProbeScriptEvent>()
                .AddTransient<SharedLibraryCore.Events.Game.LatencyProbeScriptEvent>()
                .AddSingleton(translationLookup)
                .AddDatabaseContextOptions(appConfig);

            serviceCollection.AddSingleton<ICoreEventHandler, CoreEventHandler>();
            serviceCollection.AddSource();
            HandlePluginRegistration(appConfig, serviceCollection, masterRestClient);
        }

        private static ILogger BuildDefaultLogger<T>(ApplicationConfiguration appConfig)
        {
            var collection = new ServiceCollection()
                .AddBaseLogger(appConfig)
                .BuildServiceProvider();

            return collection.GetRequiredService<ILogger<T>>();
        }
    }
}
