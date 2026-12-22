using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;
using IW4MAdmin.Application.EventParsers;
using IW4MAdmin.Application.RConParsers;

#nullable enable

namespace IW4MAdmin.Application.Plugin.CSharpScript;

/// <summary>
/// Manages the lifecycle of dynamically loaded .cs plugins with hot reload support.
/// Watches the Plugins directory for .cs file changes and automatically reloads.
/// Also loads the .cs plugins the instance is subscribed to in the plugin store, which are compiled in memory.
/// </summary>
public class CsPluginServiceHost : ICsPluginServiceHost
{
    private readonly ConcurrentDictionary<string, CsPluginInstance> _plugins = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, List<string>> _parserFilesByPath =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, IRConParser> _loadedRConParsers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IEventParser> _loadedEventParsers = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, ComponentFile> _componentFilesByPath =
        new(StringComparer.OrdinalIgnoreCase);

    // plugins from the store aren't files, so they're tracked under a made up path
    private readonly ConcurrentDictionary<string, string> _storePathsByFileName = new(StringComparer.OrdinalIgnoreCase);

    private readonly CsPluginCompiler _compiler;
    private readonly CsPluginFileWatcher _fileWatcher;
    private readonly CsPluginCommandRegistrar _commandRegistrar;
    private readonly IPluginImporter _pluginImporter;
    private readonly IServiceProvider _rootServiceProvider;
    private readonly ILogger<CsPluginServiceHost> _logger;

    // System.Text.Json caches metadata for every type it serializes (e.g. a plugin's configuration) for the life of
    // the process, which keeps unloaded plugins loaded. Its .NET Hot Reload cache reset releases them.
    private static readonly Action<Type[]?>? ClearJsonCaches = typeof(System.Text.Json.JsonSerializer).Assembly
        .GetCustomAttributes<System.Reflection.Metadata.MetadataUpdateHandlerAttribute>()
        .Select(attribute => attribute.HandlerType.GetMethod("ClearCache", BindingFlags.Public | BindingFlags.Static,
            [typeof(Type[])]))
        .FirstOrDefault(method => method is not null)
        ?.CreateDelegate<Action<Type[]?>>();

    public CsPluginServiceHost(
        IServiceProvider serviceProvider,
        CsPluginCompiler compiler,
        CsPluginFileWatcher fileWatcher,
        CsPluginCommandRegistrar commandRegistrar,
        IPluginImporter pluginImporter,
        ILogger<CsPluginServiceHost> logger)
    {
        _rootServiceProvider = serviceProvider;
        _compiler = compiler;
        _fileWatcher = fileWatcher;
        _commandRegistrar = commandRegistrar;
        _pluginImporter = pluginImporter;
        _logger = logger;

        _fileWatcher.FileChanged += OnFileChanged;
        _fileWatcher.FileDeleted += OnFileDeleted;
        _fileWatcher.FileRenamed += OnFileRenamed;
    }

    /// <inheritdoc />
    public IEnumerable<IPluginV2> LoadedPlugins
    {
        get
        {
            return _plugins.Values
                .Select(p => p.Plugin)
                .ToList();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<IRConParser> LoadedRConParsers => _loadedRConParsers.Values.ToList();

    /// <inheritdoc />
    public IReadOnlyList<IEventParser> LoadedEventParsers => _loadedEventParsers.Values.ToList();

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting C# script plugin service host");
        _logger.LogInformation("Plugins directory: {Directory}", Utilities.PluginsDirectory);

        // Load all existing .cs plugins
        var pluginFiles = Directory.GetFiles(Utilities.PluginsDirectory, "*.cs");

        if (pluginFiles.Length == 0)
        {
            _logger.LogInformation("No .cs plugins found in Plugins directory");
        }
        else
        {
            _logger.LogInformation("Found {Count} .cs plugin(s)", pluginFiles.Length);

            foreach (var pluginPath in pluginFiles)
            {
                try
                {
                    await LoadPluginAsync(pluginPath);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to load .cs plugin {FileName}", Path.GetFileName(pluginPath));
                }
            }
        }

        await LoadStorePluginsAsync(pluginFiles);

        // Enable file watching for hot reload
        _fileWatcher.Start();
    }

    /// <summary>
    /// Loads the subscribed .cs plugins. A file in the Plugins directory wins over a store plugin with the same
    /// name, as running both would handle every event twice.
    /// </summary>
    private async Task LoadStorePluginsAsync(IEnumerable<string> pluginFiles)
    {
        var localNames = pluginFiles.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (fileName, sourceCode) in _pluginImporter.DiscoverRemoteCsPlugins())
        {
            if (localNames.Contains(fileName))
            {
                _logger.LogWarning(
                    "[{FileName}] Using the copy in the Plugins directory instead of the plugin store's. Delete the file to get the store's version, which stays up to date",
                    fileName);
                continue;
            }

            var storePath = $"store/{fileName}";
            if (!_storePathsByFileName.TryAdd(fileName, storePath))
            {
                _logger.LogWarning("[{FileName}] Another subscribed plugin has the same file name; skipping", fileName);
                continue;
            }

            try
            {
                await LoadPluginAsync(storePath, sourceCode);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load .cs plugin {FileName} from the plugin store", fileName);
            }
        }
    }

    private async Task OnFileChanged(string filePath)
    {
        // A file added while running replaces the store plugin of the same name
        if (_storePathsByFileName.TryRemove(Path.GetFileName(filePath), out var storePath))
        {
            await UnloadPluginAsync(storePath);
        }

        // Check if plugin is already loaded
        var isAlreadyLoaded = _plugins.ContainsKey(filePath) || _parserFilesByPath.ContainsKey(filePath) ||
                              _componentFilesByPath.ContainsKey(filePath);

        if (isAlreadyLoaded)
        {
            // Reload existing plugin
            await UnloadPluginAsync(filePath);
        }

        await LoadPluginAsync(filePath);
    }

    private async Task OnFileDeleted(string filePath)
    {
        await UnloadPluginAsync(filePath);
    }

    private async Task OnFileRenamed(string oldPath, string newPath)
    {
        await UnloadPluginAsync(oldPath);

        // Load with new name if it's still a .cs file
        if (newPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            await LoadPluginAsync(newPath);
        }
    }

    /// <param name="pluginPath">Path of the .cs file</param>
    /// <param name="sourceCode">Source code to use instead of reading the file</param>
    private async Task LoadPluginAsync(string pluginPath, string? sourceCode = null)
    {
        var fileName = Path.GetFileName(pluginPath);
        CsPluginInstance? instance = null;

        try
        {
            var loadContext = new CsPluginLoadContext();
            var assembly = sourceCode is null
                ? await _compiler.CompileFromFile(pluginPath, loadContext)
                : _compiler.CompileFromSource(sourceCode, fileName, loadContext);

            var loadableTypes = assembly.GetTypes()
                .Where(t => t is { IsInterface: false, IsAbstract: false })
                .ToList();

            // A .cs file may contribute a plugin (IPluginV2), parser definitions (IParserDefinition),
            // named components (INamedComponent contracts), or any mix. The host materializes parser
            // definitions into concrete parsers it owns; the manager projects them. Components are
            // live instances held in their contract's INamedComponentRegistry<T>.
            var pluginType = loadableTypes
                .FirstOrDefault(t => t.GetInterface(nameof(IPluginV2)) != null);
            var parserTypes = loadableTypes
                .Where(t => t.GetInterface(nameof(IParserDefinition)) != null)
                .ToList();
            var componentTypes = loadableTypes
                .Where(t => !t.ContainsGenericParameters && t.GetInterface(nameof(IPluginV2)) == null &&
                            t.GetInterface(nameof(IParserDefinition)) == null && GetComponentContracts(t).Any())
                .ToList();

            if (pluginType is null && parserTypes.Count == 0 && componentTypes.Count == 0)
            {
                // Not necessarily an error: the file may be a work-in-progress that does not yet
                // implement any contract. Skip it rather than crashing the load pass.
                var availableTypes = string.Join(", ", assembly.GetTypes().Select(t => t.FullName));
                _logger.LogWarning(
                    "[{FileName}] No IPluginV2, IParserDefinition or INamedComponent implementation found; skipping. Available types: {AvailableTypes}",
                    fileName, availableTypes);
                return;
            }

            if (parserTypes.Count > 0)
            {
                LoadParsers(pluginPath, fileName, parserTypes);
            }

            if (componentTypes.Count > 0)
            {
                // Components are live code from this file's assembly. When the file has no plugin, the
                // component registration owns the load context and unloads it; otherwise the plugin
                // instance does.
                LoadComponents(pluginPath, fileName, componentTypes, pluginType is null ? loadContext : null);
            }

            // Parser/component-only file: nothing more to do. Parser configuration is copied into
            // host-owned parser instances; components keep their own assembly loaded until removed.
            if (pluginType is null)
            {
                return;
            }

            _logger.LogDebug("Found plugin type: {TypeName}", pluginType.FullName);

            var scopedProvider = CreatePluginScopedProvider(pluginType);

            instance = new CsPluginInstance(pluginPath)
            {
                LoadContext = loadContext,
                PluginServiceProvider = scopedProvider,
                Plugin = (IPluginV2)ActivatorUtilities.CreateInstance(scopedProvider, pluginType)
            };

            // Discover and register commands from the plugin assembly
            _commandRegistrar.RegisterCommands(instance, assembly);
            _plugins[pluginPath] = instance;

            _logger.LogInformation("[{FileName}] Loaded: {PluginName} v{Version} by {Author}",
                fileName, instance.Plugin.Name, instance.Plugin.Version, instance.Plugin.Author);
        }
        catch (Exception ex)
        {
            // Clean up instance and any components if partially created
            await UnloadComponentsAsync(pluginPath);
            instance?.Dispose();
            _logger.LogError(ex, "[{FileName}] Failed to load", fileName);
            throw;
        }
    }

    private async Task UnloadPluginAsync(string pluginPath)
    {
        if (_parserFilesByPath.TryRemove(pluginPath, out var parserNames))
        {
            foreach (var name in parserNames)
            {
                _loadedRConParsers.TryRemove(name, out _);
                _loadedEventParsers.TryRemove(name, out _);
                _logger.LogInformation("[{FileName}] Unloaded parser: {ParserName}",
                    Path.GetFileName(pluginPath), name);
            }
        }

        // Components first: consumers (possibly the plugin in this same file) stop seeing them before
        // the plugin itself is disposed.
        await UnloadComponentsAsync(pluginPath);

        if (!_plugins.TryRemove(pluginPath, out var instance))
        {
            return;
        }

        var fileName = instance.FileName;
        var pluginName = instance.Plugin.Name ?? "Unknown";

        _logger.LogInformation("[{FileName}] Unloading {PluginName}...", fileName, pluginName);

        // Unregister commands before disposing
        _commandRegistrar.UnregisterCommands(instance);

        // Dispose the instance (this calls Dispose on plugin if IDisposable, and unloads context)
        instance.Dispose();
        ClearJsonCaches?.Invoke(null);

        // Wait for GC to collect the context
        var unloaded = await instance.WaitForUnloadAsync();

        if (unloaded)
        {
            _logger.LogInformation("[{FileName}] Unloaded successfully", fileName);
        }
        else
        {
            _logger.LogWarning("[{FileName}] Context may not have fully unloaded - check for lingering references",
                fileName);
        }
    }

    /// <summary>
    /// Materializes each parser definition into a concrete RCon/event parser the host owns,
    /// replacing any parser already loaded under the same name. The manager projects these via
    /// <see cref="LoadedRConParsers" />/<see cref="LoadedEventParsers" />; the host never mutates
    /// manager state directly.
    /// </summary>
    private void LoadParsers(string pluginPath, string fileName, IEnumerable<Type> parserTypes)
    {
        var loadedNames = new List<string>();

        foreach (var parserType in parserTypes)
        {
            var definition = (IParserDefinition)ActivatorUtilities.CreateInstance(_rootServiceProvider, parserType);

            var rconParser = ActivatorUtilities.CreateInstance<DynamicRConParser>(_rootServiceProvider);
            var eventParser = ActivatorUtilities.CreateInstance<DynamicEventParser>(_rootServiceProvider);
            rconParser.Name = definition.Name;
            rconParser.SupportsArenaLobby = definition.SupportsArenaLobby;
            eventParser.Name = definition.Name;
            definition.Configure(rconParser, eventParser);

            _loadedRConParsers[definition.Name] = rconParser;
            _loadedEventParsers[definition.Name] = eventParser;

            loadedNames.Add(definition.Name);
            _logger.LogInformation("[{FileName}] Loaded parser: {ParserName}", fileName, definition.Name);
        }

        _parserFilesByPath[pluginPath] = loadedNames;
    }

    /// <summary>
    /// Component contracts implemented by <paramref name="type" />: interfaces deriving from
    /// <see cref="INamedComponent" /> that are declared in a shared (non-collectible) assembly. Contracts
    /// declared inside a plugin file are ignored: other files could not see them, and a host-owned registry
    /// for them would keep the plugin's load context alive.
    /// </summary>
    private static IEnumerable<Type> GetComponentContracts(Type type) =>
        type.GetInterfaces()
            .Where(contract => contract != typeof(INamedComponent) &&
                               typeof(INamedComponent).IsAssignableFrom(contract) &&
                               contract is { ContainsGenericParameters: false, Assembly.IsCollectible: false });

    /// <summary>
    /// Creates each component and registers it in the registry of every contract it implements.
    /// A component whose name is already taken by another file is rejected rather than replacing it,
    /// so unloading one file can never remove a component another file registered.
    /// </summary>
    private void LoadComponents(string pluginPath, string fileName, IEnumerable<Type> componentTypes,
        CsPluginLoadContext? ownedContext)
    {
        // components resolve their dependencies through a scope of their own, so services built over their
        // types (e.g. ILogger<TComponent>) are released with them instead of being cached by the root
        var componentFile = new ComponentFile(ownedContext,
            new PluginScopedServiceProvider(new ServiceCollection(), _rootServiceProvider, _logger));

        foreach (var componentType in componentTypes)
        {
            INamedComponent component;
            try
            {
                component = (INamedComponent)ActivatorUtilities.CreateInstance(componentFile.Services, componentType);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[{FileName}] Failed to create component {TypeName}", fileName,
                    componentType.FullName);
                continue;
            }

            var registered = false;

            foreach (var contract in GetComponentContracts(componentType))
            {
                var registry = (INamedComponentRegistryWriter)_rootServiceProvider.GetRequiredService(
                    typeof(INamedComponentRegistry<>).MakeGenericType(contract));

                if (!registry.TryAdd(pluginPath, component, out var existingOwner))
                {
                    _logger.LogWarning(
                        "[{FileName}] {Contract} component {ComponentName} is already registered by {ExistingFile}; skipping",
                        fileName, contract.Name, component.Name, Path.GetFileName(existingOwner));
                    continue;
                }

                componentFile.Registries.Add(registry);
                registered = true;
                _logger.LogInformation("[{FileName}] Loaded {Contract} component: {ComponentName}", fileName,
                    contract.Name, component.Name);
            }

            if (!registered)
            {
                (component as IDisposable)?.Dispose();
            }
        }

        _componentFilesByPath[pluginPath] = componentFile;
    }

    /// <summary>
    /// Removes the components a file registered, disposes them, and unloads the file's load context when
    /// the components owned it.
    /// </summary>
    private async Task UnloadComponentsAsync(string pluginPath)
    {
        if (!_componentFilesByPath.TryRemove(pluginPath, out var componentFile))
        {
            return;
        }

        var fileName = Path.GetFileName(pluginPath);
        var contextRef = RemoveComponents(pluginPath, fileName, componentFile);

        if (contextRef is null)
        {
            return;
        }

        ClearJsonCaches?.Invoke(null);

        // Lookups in flight keep the old assembly alive until they finish, so give them time.
        for (var attempt = 0; attempt < 10 && contextRef.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            if (contextRef.IsAlive)
            {
                await Task.Delay(100);
            }
        }

        if (contextRef.IsAlive)
        {
            _logger.LogWarning(
                "[{FileName}] Component context may not have fully unloaded - check for consumers holding component references",
                fileName);
        }
        else
        {
            _logger.LogDebug("[{FileName}] Component context unloaded", fileName);
        }
    }

    /// <summary>
    /// Kept separate (and not inlined) so no strong reference to the components or their load context
    /// survives on the caller's stack while it waits for the context to be collected.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? RemoveComponents(string pluginPath, string fileName, ComponentFile componentFile)
    {
        var removed = new HashSet<INamedComponent>(ReferenceEqualityComparer.Instance);

        foreach (var registry in componentFile.Registries)
        {
            foreach (var component in registry.RemoveOwner(pluginPath))
            {
                removed.Add(component);
                _logger.LogInformation("[{FileName}] Unloaded {Contract} component: {ComponentName}", fileName,
                    registry.ComponentType.Name, component.Name);
            }
        }

        foreach (var component in removed)
        {
            try
            {
                (component as IDisposable)?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[{FileName}] Failed to dispose component {ComponentName}", fileName,
                    component.Name);
            }
        }

        componentFile.Services.Dispose();

        if (componentFile.OwnedContext is null)
        {
            return null;
        }

        var contextRef = new WeakReference(componentFile.OwnedContext);
        componentFile.OwnedContext.Unload();
        // the caller's async state machine still holds componentFile, so drop its strong reference
        componentFile.OwnedContext = null;
        return contextRef;
    }

    private sealed class ComponentFile(CsPluginLoadContext? ownedContext, PluginScopedServiceProvider services)
    {
        public CsPluginLoadContext? OwnedContext { get; set; } = ownedContext;
        public PluginScopedServiceProvider Services { get; } = services;
        public HashSet<INamedComponentRegistryWriter> Registries { get; } = [];
    }

    /// <summary>
    /// Creates a plugin-scoped service provider that can resolve:
    /// 1. Services registered by the plugin's RegisterDependencies (built with root provider for their deps)
    /// 2. All services from the root provider
    /// </summary>
    private PluginScopedServiceProvider CreatePluginScopedProvider(Type pluginType)
    {
        // Collect the plugin's service registrations
        var pluginServices = new ServiceCollection();

        var registrationMethod = pluginType.GetMethod(
            nameof(IPluginV2.RegisterDependencies),
            BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);

        if (registrationMethod is null)
        {
            return new PluginScopedServiceProvider(pluginServices, _rootServiceProvider, _logger);
        }

        // Validate method signature
        var parameters = registrationMethod.GetParameters();
        if (parameters.Length == 1 && parameters[0].ParameterType == typeof(IServiceCollection))
        {
            // if this fails we want the developer to be informed immediately instead
            // of runtime DI inconsistencies 
            _logger.LogDebug("Invoking RegisterDependencies for {TypeName}", pluginType.Name);
            registrationMethod.Invoke(null, [pluginServices]);
        }
        else
        {
            _logger.LogWarning(
                "RegisterDependencies for {TypeName} has invalid signature. Expected: static void RegisterDependencies(IServiceCollection)",
                pluginType.Name);
        }

        // Build a composite provider that:
        // 1. First tries to resolve from plugin-registered services (instantiated with root provider)
        // 2. Falls back to root provider for everything else
        return new PluginScopedServiceProvider(pluginServices, _rootServiceProvider, _logger);
    }

    public void Dispose()
    {
        _fileWatcher.Dispose();

        foreach (var (path, componentFile) in _componentFilesByPath)
        {
            RemoveComponents(path, Path.GetFileName(path), componentFile);
        }

        _componentFilesByPath.Clear();

        foreach (var instance in _plugins.Values)
        {
            instance.Dispose();
        }

        _plugins.Clear();
    }
}
