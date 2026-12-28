#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Database.Models;
using SharedLibraryCore.Interfaces;

namespace SharedLibraryCore.RCon;

/// <summary>A server that is controlled over RCON and writes its log to a file, in the way its parser says</summary>
public sealed class RConServerConnection(Server server, IRConConnection connection) : IGameServerConnection
{
    // it can be set to another one after this was made
    private IRConParser Parser => server.RconParser;

    public bool IsLive => false;

    public IRConConnection RemoteConnection => connection;

    public IGameLogReader? CreateLogReader(IEventParser eventParser) => null;

    public async Task<IStatusResponse?> GetStatusAsync(CancellationToken token) => await Parser.GetStatusAsync(connection, token);

    public Task<string[]> ExecuteCommandAsync(string command, CancellationToken token) =>
        Parser.ExecuteCommandAsync(connection, command, token);

    public Task<Dvar<T>> GetDvarAsync<T>(string name, T? fallbackValue, CancellationToken token) =>
        Parser.GetDvarAsync(connection, name, fallbackValue!, token);

    public Task SetDvarAsync(string name, object value, CancellationToken token, Action<DateTime>? onSent = null) =>
        Parser.SetDvarAsync(connection, name, value, token, onSent);

    public Task SayAsync(string message, CancellationToken token) =>
        server.ExecuteCommandAsync(FormatSay(server, message), token);

    /// <summary>The command that shows a message to everyone</summary>
    public static string FormatSay(Server server, string message)
    {
        var format = server.RconParser.Configuration.CommandPrefixes.Say ?? "";
        return string.Format(format, WithName(server, format, message));
    }

    public Task TellAsync(EFClient client, string message, CancellationToken token)
    {
        var format = Parser.Configuration.CommandPrefixes.Tell;
        return server.ExecuteCommandAsync(string.Format(format, client.TemporalClientNumber, WithName(server, format, message)), token);
    }

    public Task KickAsync(EFClient client, string reason, CancellationToken token) =>
        server.ExecuteCommandAsync(string.Format(Parser.Configuration.CommandPrefixes.Kick, client.TemporalClientNumber, reason), token);

    // who they are, and what others could use to pass for them
    private static readonly string[] NotSettings = ["name", "ip", "qport"];
    private static readonly string[] NotSettingsWith =
        ["pass", "challenge", "ticket", "token", "auth", "secret", "session", "key", "guid", "xuid", "steam", "playerid", "addr"];

    public async Task<IReadOnlyDictionary<string, string>?> GetPlayerSettingsAsync(EFClient client, CancellationToken token)
    {
        var told = await Parser.GetClientUserInfoAsync(connection, client.TemporalClientNumber, client.CleanedName, token);

        // some games look for a part of the name, and can find someone else
        if (told is null || (told.TryGetValue("name", out var name) &&
                             !string.Equals(name.StripColors().Trim(), client.CleanedName?.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var settings = told.Where(pair => pair.Value.Length > 0 && !NotSettings.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) &&
                                          !NotSettingsWith.Any(part => pair.Key.Contains(part, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return settings.Count > 0 ? settings : null;
    }

    // the game puts a name in front by itself, unless it is told to show only the text
    private static string WithName(Server server, string format, string message) =>
        $"{(format.Contains("raw") ? server.MessagePrefix : "")}{message}";

    public void Dispose() => connection.Dispose();
}
