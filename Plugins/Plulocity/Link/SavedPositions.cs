using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace IW4MAdmin.Plugins.Plulocity.Link;

/// <summary>How far IW4MAdmin had got with a server when it was last running, and who was on then</summary>
public sealed record SavedPosition(uint Start, ulong Sequence, IReadOnlyList<PlayerJoined> Players);

/// <summary>
/// Remembers for a network where to go on after a restart of IW4MAdmin, so that what happens meanwhile is not lost
/// </summary>
/// <param name="path">the file, or null to forget</param>
public sealed class SavedPositions(string? path, ILogger logger)
{
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, SavedPosition> _positions = Load(path, logger);
    private bool _hasFailed;

    public IReadOnlyDictionary<string, SavedPosition> All => _positions;

    public SavedPosition? Of(string server) => _positions.GetValueOrDefault(server);

    public void Set(string server, SavedPosition position) => _positions[server] = position;

    public void Forget(string server) => _positions.TryRemove(server, out _);

    private static ConcurrentDictionary<string, SavedPosition> Load(string? path, ILogger logger)
    {
        try
        {
            if (path is not null && File.Exists(path) &&
                JsonSerializer.Deserialize<Dictionary<string, SavedPosition>>(File.ReadAllText(path)) is { } saved)
            {
                return new ConcurrentDictionary<string, SavedPosition>(saved);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not read where to go on with a network, so what happened meanwhile is not known");
        }

        return new ConcurrentDictionary<string, SavedPosition>();
    }

    public void Save()
    {
        if (path is null)
        {
            return;
        }

        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".new", JsonSerializer.Serialize(_positions));
                File.Move(path + ".new", path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Log(_hasFailed ? LogLevel.Debug : LogLevel.Warning, ex, "Could not save how far IW4MAdmin has got with a network");
            _hasFailed = true;
        }
    }
}
