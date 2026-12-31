using System;
using System.Collections.Concurrent;
using System.IO;
using SharedLibraryCore;

namespace IW4MAdmin.Application.IO;

/// <summary>
/// Reports edits to configuration files. The host's live in <c>Configuration/</c>, each plugin's in its
/// own folder, so a folder is watched from the moment a file in it is registered.
/// </summary>
public sealed class ConfigurationWatcher : IDisposable
{
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, Action<string>> _registeredActions = new();
    private readonly object _watcherLock = new();
    private bool _enabled;

    public ConfigurationWatcher()
    {
        Watch(Path.Join(Utilities.OperatingDirectory, "Configuration"));
    }

    public void Dispose()
    {
        lock (_watcherLock)
        {
            foreach (var watcher in _watchers.Values)
            {
                watcher.Changed -= WatcherOnChanged;
                watcher.Dispose();
            }

            _watchers.Clear();
        }
    }

    public void Register(string fileName, Action<string> fileUpdated)
    {
        _registeredActions.TryAdd(fileName, fileUpdated);

        if (Path.GetDirectoryName(fileName) is { Length: > 0 } directory)
        {
            Watch(directory);
        }
    }

    public void Unregister(string fileName)
    {
        if (fileName is not null)
        {
            _registeredActions.TryRemove(fileName, out _);
        }
    }

    public void Enable()
    {
        lock (_watcherLock)
        {
            _enabled = true;
            foreach (var watcher in _watchers.Values)
            {
                watcher.EnableRaisingEvents = true;
            }
        }
    }

    private void Watch(string directory)
    {
        lock (_watcherLock)
        {
            if (_watchers.ContainsKey(directory))
            {
                return;
            }

            var watcher = new FileSystemWatcher
            {
                Path = directory,
                Filter = "*.json",
                NotifyFilter = NotifyFilters.LastWrite
            };
            watcher.Changed += WatcherOnChanged;
            watcher.EnableRaisingEvents = _enabled;
            _watchers[directory] = watcher;
        }
    }

    private void WatcherOnChanged(object sender, FileSystemEventArgs eventArgs)
    {
        if (!_registeredActions.TryGetValue(eventArgs.FullPath, out var value) ||
            eventArgs.ChangeType != WatcherChangeTypes.Changed ||
            new FileInfo(eventArgs.FullPath).Length == 0)
        {
            return;
        }

        value.Invoke(eventArgs.FullPath);
    }
}
