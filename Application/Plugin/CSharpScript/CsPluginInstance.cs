using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SharedLibraryCore.Interfaces;

#nullable enable

namespace IW4MAdmin.Application.Plugin.CSharpScript;

/// <summary>
/// Tracks the state of a single loaded .cs plugin.
/// <para>
/// Every strong reference this instance holds into the plugin's load context (the context itself, the
/// plugin, its service provider and its commands) is released on <see cref="Dispose" />, so that
/// <see cref="WaitForUnloadAsync" /> observes only references held elsewhere, i.e. genuine leaks.
/// </para>
/// </summary>
public class CsPluginInstance(string filePath) : IDisposable
{
    private CsPluginLoadContext? _loadContext;
    private IServiceProvider? _pluginServiceProvider;
    private IPluginV2? _plugin;
    private WeakReference? _contextWeakRef;

    private string FilePath { get; } = filePath;
    public string FileName => Path.GetFileName(FilePath);

    public required CsPluginLoadContext LoadContext
    {
        get => _loadContext ?? throw new ObjectDisposedException(FileName);
        init => _loadContext = value;
    }

    public required IServiceProvider PluginServiceProvider
    {
        get => _pluginServiceProvider ?? throw new ObjectDisposedException(FileName);
        init => _pluginServiceProvider = value;
    }

    public required IPluginV2 Plugin
    {
        get => _plugin ?? throw new ObjectDisposedException(FileName);
        init => _plugin = value;
    }

    /// <summary>
    /// Tracks commands registered by this plugin so they can be safely unregistered on unload.
    /// </summary>
    public List<IManagerCommand> RegisteredCommands { get; } = [];

    /// <summary>
    /// Waits for the AssemblyLoadContext to be garbage collected after <see cref="Dispose" />.
    /// </summary>
    /// <returns>True if the context was unloaded, false if references still exist</returns>
    public async Task<bool> WaitForUnloadAsync()
    {
        if (_contextWeakRef is null)
        {
            // never loaded, or not disposed yet: nothing has been unloaded to wait for
            return _loadContext is null;
        }

        // Try multiple GC cycles to allow finalization
        for (var i = 0; i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            if (!_contextWeakRef.IsAlive)
            {
                return true;
            }

            // Small delay between attempts
            await Task.Delay(100);
        }

        return false;
    }

    public void Dispose()
    {
        if (_loadContext is null)
        {
            return;
        }

        try
        {
            // Dispose the plugin if it implements IDisposable
            _plugin?.Dispose();
        }
        finally
        {
            // Dispose the plugin service provider if it implements IDisposable
            (_pluginServiceProvider as IDisposable)?.Dispose();

            // Release this instance's own references into the context before unloading it, so the
            // unload check is not defeated by the instance the host is still holding while it waits.
            _plugin = null;
            _pluginServiceProvider = null;
            RegisteredCommands.Clear();

            _contextWeakRef = new WeakReference(_loadContext);
            _loadContext.Unload();
            _loadContext = null;
        }
    }
}
