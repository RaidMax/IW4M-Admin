using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharedLibraryCore;
using SharedLibraryCore.Helpers;

namespace IW4MAdmin.Plugins.Plulocity;

/// <summary>
/// How a Plulocity proxy tells of the servers behind it, version 1. Its status has a line "plulocity: 1", and the
/// "plulocity" command answers with a JSON object per line: the network first, then each server.
/// Lines and fields that are not known are ignored, so that either side can grow.
/// </summary>
public static partial class PlulocityProtocol
{
    public const string ListCommand = "plulocity";

    [GeneratedRegex(@"^\s*plulocity: *[1-9]\d*\s*$")]
    private static partial Regex StatusLine();

    public static string MoveCommand(int clientNumber, string serverName) =>
        $"{ListCommand} move {clientNumber} {serverName}";

    /// <param name="id">as in the log of the server they are on</param>
    /// <param name="serverName">where to</param>
    public static string MoveCommand(string id, string serverName) => $"{ListCommand} move id:{id} {serverName}";

    /// <param name="id">as in the log of the server they are on</param>
    public static string WhereCommand(string id) => $"{ListCommand} where {id}";

    public static string SayCommand(string serverName, string message) =>
        $"{ListCommand} say {serverName} {message}";

    /// <summary>If a status reply comes from a network rather than a single server</summary>
    public static bool IsNetwork(string[]? statusLines) => statusLines?.Any(line => StatusLine().IsMatch(line)) ?? false;

    /// <summary>Reads the reply to <see cref="ListCommand"/>. Null if any of it is missing or cannot be read</summary>
    public static GameNetwork? ReadNetwork(IEnumerable<string> response)
    {
        var name = "";
        var game = "";
        int? expected = null;
        string?[] can = [];
        int? port = null;
        string? address = null;
        var isNetwork = false;
        var servers = new List<GameNetworkServer>();
        List<string> rescued = [];

        try
        {
            foreach (var line in Objects(response))
            {
                using var document = JsonDocument.Parse(line);
                var item = document.RootElement;

                if (item.TryGetProperty("plulocity", out _))
                {
                    isNetwork = true;
                    name = Text(item, "name");
                    game = Text(item, "game");
                    port = item.TryGetProperty("port", out var number) && number.GetInt32() is > 0 and <= 65535 and var valid
                        ? valid
                        : null;
                    address = PublicAddress(Text(item, "address"));
                    expected = item.TryGetProperty("servers", out var count) ? count.GetInt32() : null;
                    can = item.TryGetProperty("can", out var abilities)
                        ? abilities.EnumerateArray().Where(ability => ability.ValueKind == JsonValueKind.String)
                            .Select(ability => ability.GetString()).ToArray()
                        : [];
                }
                else if (item.TryGetProperty("moves", out var moves))
                {
                    rescued = moves.EnumerateArray().Where(move => Flag(move, "rescued"))
                        .Select(move => Text(move, "id")).ToList();
                }
                else if (item.TryGetProperty("server", out var server))
                {
                    servers.Add(new GameNetworkServer(server.GetString() ?? "", Text(item, "map"), Text(item, "mode"),
                        item.TryGetProperty("slots", out var slots) ? slots.GetInt32() : 0,
                        Flag(item, "online"), Flag(item, "open"), Flag(item, "default"),
                        item.TryGetProperty("players", out var players)
                            ? players.EnumerateArray().Select(player => player.GetInt32()).ToList()
                            : [],
                        Text(item, "game"),
                        item.TryGetProperty("ids", out var ids)
                            ? ids.EnumerateArray().Select(id => id.GetString() ?? "").ToList()
                            : [],
                        IPAddress.TryParse(Text(item, "proxy"), out var proxy) ? proxy : null));
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }

        return isNetwork && (expected is null || expected == servers.Count)
            ? new GameNetwork(name, can.Contains("move"), can.Contains("say"), servers, port, address,
                can.Contains("id"), can.Contains("where"), rescued, game, can.Contains("log"))
            : null;
    }

    /// <summary>Players cannot use an internal address, so it is as good as none</summary>
    private static string? PublicAddress(string address) =>
        address.Length == 0 || IPAddress.TryParse(address, out var ip) && ip.IsInternal() ? null : address;

    /// <summary>Reads the reply to a move or a message</summary>
    public static ServerNetworkResult ReadResult(IEnumerable<string> response) =>
        ReadAnswer(response, item => new ServerNetworkResult(Flag(item, "ok"), Text(item, "reason"))) ??
        new ServerNetworkResult(false);

    /// <summary>Reads the reply to <see cref="WhereCommand"/>. Null if there is none</summary>
    public static GameNetworkLocation? ReadLocation(IEnumerable<string> response) => ReadAnswer(response,
        item => new GameNetworkLocation(Flag(item, "ok"), Text(item, "server"), Text(item, "from"), Flag(item, "rescued")));

    private static TAnswer? ReadAnswer<TAnswer>(IEnumerable<string> response, Func<JsonElement, TAnswer> read)
        where TAnswer : class
    {
        try
        {
            foreach (var line in Objects(response))
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("ok", out _))
                {
                    return read(document.RootElement);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // as good as no answer
        }

        return null;
    }

    private static IEnumerable<string> Objects(IEnumerable<string> response) =>
        response.Select(line => line.Trim().Trim('\0')).Where(line => line.StartsWith('{'));

    private static string Text(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool Flag(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}
