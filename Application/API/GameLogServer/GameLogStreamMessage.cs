#nullable enable
using System.Text.Json.Serialization;

namespace IW4MAdmin.Application.API.GameLogServer;

/// <summary>
/// One line of the answer of a log server that sends its log as it is written, see <see cref="IO.GameLogReaderStream"/>
/// </summary>
internal sealed record GameLogStreamMessage
{
    /// <summary>What to ask for to go on after this one</summary>
    [JsonPropertyName("next_key")] public string? NextKey { get; init; }

    /// <summary>Lines before this one that the server no longer has</summary>
    [JsonPropertyName("missed")] public long Missed { get; init; }

    /// <summary>New lines of the log</summary>
    [JsonPropertyName("data")] public string? Data { get; init; }
}
