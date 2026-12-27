#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Interfaces;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.IO;

/// <summary>
/// Reads a game log over one HTTP response that does not end. The server sends a line of JSON whenever the game has logged
/// something, and an empty one now and then to show that it is there. After a lost connection it goes on where it was.
/// <para>
/// The address is that of a log server with the scheme <see cref="Scheme"/>: http+stream://user:password@host:port
/// </para>
/// </summary>
internal sealed class GameLogReaderStream : IStreamedGameLogReader, IDisposable
{
    public const string Scheme = "http+stream";
    private const string FromNow = "next";
    private const string ContentType = "application/x-ndjson";

    /// <summary>The server says something at least every 5 seconds</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>It is back soon after a restart, so that is only worth mentioning if it is not</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly IEventParser _eventParser;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly HttpClient _client;
    private readonly string _path;
    private string _key = FromNow;
    private DateTimeOffset _lastHeard;
    private string? _lastError;

    public GameLogReaderStream(Uri[] gameLogServerUris, IEventParser parser, ILogger<GameLogReaderStream> logger,
        TimeProvider timeProvider)
    {
        _eventParser = parser;
        _logger = logger;
        _timeProvider = timeProvider;
        _path = gameLogServerUris[1].LocalPath.ToBase64UrlSafeString();

        var address = gameLogServerUris[0];
        _client = new HttpClient
        {
            BaseAddress = new UriBuilder(Uri.UriSchemeHttp, address.Host, address.Port).Uri,
            Timeout = Timeout.InfiniteTimeSpan
        };
        _client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(ContentType));

        if (!string.IsNullOrEmpty(address.UserInfo))
        {
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(address.UserInfo))));
        }
    }

    public long Length => -1;
    public int UpdateInterval => 0;

    public Task<IEnumerable<GameEvent>> ReadEventsFromLog(long fileSizeDiff, long startPosition, Server server) =>
        throw new NotSupportedException($"This log is only read with {nameof(StreamEventsAsync)}");

    public void Dispose() => _client.Dispose();

    public async IAsyncEnumerable<GameEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken token)
    {
        _lastHeard = _timeProvider.GetUtcNow();

        while (!token.IsCancellationRequested)
        {
            using (var response = await ConnectAsync(token))
            {
                using var reader = response is null ? null : new StreamReader(await response.Content.ReadAsStreamAsync(token));

                while (reader is not null && await ReadMessageAsync(reader, token) is { } message)
                {
                    foreach (var gameEvent in Accept(message))
                    {
                        yield return gameEvent;
                    }
                }
            }

            await Task.Delay(RetryDelay, _timeProvider, token);
        }
    }

    private async Task<HttpResponseMessage?> ConnectAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(Silence);

        try
        {
            var response = await _client.GetAsync($"log/{_path}/{Uri.EscapeDataString(_key)}",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == ContentType)
            {
                return response;
            }

            response.Dispose();
            // no use in waiting for this to get better by itself
            Complain($"the server answered {(int)response.StatusCode}", null, TimeSpan.Zero);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            Complain(ex.Message, ex, Patience);
        }

        return null;
    }

    /// <returns>null if the connection is of no more use</returns>
    private async Task<Message?> ReadMessageAsync(StreamReader reader, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);

        try
        {
            while (true)
            {
                timeout.CancelAfter(Silence);

                if (await reader.ReadLineAsync(timeout.Token) is not { } line)
                {
                    return null;
                }

                _lastHeard = _timeProvider.GetUtcNow();
                _lastError = null;

                if (line.Length > 0)
                {
                    return JsonSerializer.Deserialize<Message>(line) ?? new Message();
                }
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
                                   ex is IOException or OperationCanceledException or JsonException)
        {
            _logger.LogDebug(ex, "Lost the connection to {Address}", _client.BaseAddress);
            return null;
        }
    }

    private IEnumerable<GameEvent> Accept(Message message)
    {
        // there may be others one day
        if (message.Type != "log")
        {
            yield break;
        }

        _key = message.NextKey ?? _key;

        if (message.Missed > 0)
        {
            _logger.LogWarning("{Count} lines of the game log are lost, as the connection to {Address} was away for too long",
                message.Missed, _client.BaseAddress);
        }

        foreach (var line in (message.Data ?? "").Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0))
        {
            GameEvent gameEvent;

            try
            {
                gameEvent = _eventParser.GenerateGameEvent(line);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not properly parse event line {EventLine}", line);
                continue;
            }

            yield return gameEvent;
        }
    }

    // the same reason every second is only worth saying once
    private void Complain(string reason, Exception? ex, TimeSpan patience)
    {
        if (reason == _lastError || _timeProvider.GetUtcNow() - _lastHeard < patience)
        {
            return;
        }

        _lastError = reason;
        _logger.LogError(ex, "Cannot get the game log from {Address}: {Reason}", _client.BaseAddress, reason);
    }

    private sealed record Message
    {
        [JsonPropertyName("type")] public string? Type { get; init; }
        [JsonPropertyName("next_key")] public string? NextKey { get; init; }
        [JsonPropertyName("missed")] public long Missed { get; init; }
        [JsonPropertyName("data")] public string? Data { get; init; }
    }
}
