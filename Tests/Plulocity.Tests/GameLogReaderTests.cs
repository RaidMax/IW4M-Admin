using System.Net;
using System.Net.Sockets;
using IW4MAdmin.Application;
using IW4MAdmin.Application.EventParsers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;
using Xunit;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Plulocity.Tests;

/// <summary>Logs that are asked for news, from a file or a log server.</summary>
[Collection("Shares the global translations and events")]
public class GameLogReaderTests
{
    private readonly Server _server = Check.Server(new Data.Models.Server.EFServer { Port = 1 });

    private static IGameLogReader Reader(string name, ILoggerFactory loggers, params object[] args)
    {
        var type = typeof(ApplicationManager).Assembly.GetType($"IW4MAdmin.Application.IO.{name}", true)!;
        var parser = new BaseEventParser(GroupTests.Regexes(), NullLogger.Instance, new ApplicationConfiguration(), null!);
        var logger = Activator.CreateInstance(typeof(Logger<>).MakeGenericType(type), loggers)!;
        return (IGameLogReader)Activator.CreateInstance(type, [args[0], parser, logger, .. args[1..]])!;
    }

    [Fact]
    public async Task A_file_gives_what_is_written_from_the_start_on_also_after_it_was_emptied()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "  0:01 say;1;0;Ann;before\n");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var events = Reader("GameLogReader", NullLoggerFactory.Instance, path).ReadEventsAsync(_server, timeout.Token)
                .GetAsyncEnumerator(timeout.Token);
            var next = events.MoveNextAsync();
            await Task.Delay(100, timeout.Token);

            await File.AppendAllTextAsync(path, "  0:02 say;1;0;Ann;one\n", timeout.Token);
            Assert.True(await next);
            Assert.Equal("one", events.Current.Data);

            next = events.MoveNextAsync();
            await File.WriteAllTextAsync(path, "\n", timeout.Token);
            await Task.Delay(700, timeout.Token);
            await File.AppendAllTextAsync(path, "  0:01 say;1;0;Ann;two\n", timeout.Token);
            Assert.True(await next);
            Assert.Equal("two", events.Current.Data);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(40, 1)]
    public async Task A_log_server_that_is_away_is_only_worth_an_error_after_a_while(int secondsPerLook, int errors)
    {
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)free.LocalEndpoint).Port}/");
        free.Stop();

        var log = new Errors();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var reader = Reader("GameLogReaderHttp", log, new[] { address, new Uri("file:///games_mp.log") }, new Clock(secondsPerLook));
        var reading = Task.Run(async () =>
        {
            await foreach (var _ in reader.ReadEventsAsync(_server, timeout.Token)) { }
        }, CancellationToken.None);

        while (log.All < 2) await Task.Delay(50, timeout.Token);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        Assert.Equal(errors, log.Count);
    }

    private sealed class Clock(int secondsPerLook) : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now += TimeSpan.FromSeconds(secondsPerLook);
    }

    private sealed class Errors : ILoggerFactory, ILogger
    {
        public int Count { get; private set; }
        public int All { get; private set; }
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
        {
            if (level >= LogLevel.Error) Count++;
            All++;
        }
    }
}
