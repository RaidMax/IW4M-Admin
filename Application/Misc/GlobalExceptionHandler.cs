using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;

namespace IW4MAdmin.Application.Misc;

/// <summary>
/// logs exceptions nothing else caught, which are mostly thrown by plugins
/// </summary>
public static class GlobalExceptionHandler
{
    private static int _blazorTeardownFaultCount;
    private static DateTime _lastTeardownSummaryUtc = DateTime.UtcNow;
    private static readonly Lock TeardownSummaryLock = new();
    private static readonly TimeSpan TeardownSummaryInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// the runtime ends the process after this, so all that can be done is to leave the reason in the log
    /// </summary>
    public static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception;
        Utilities.DefaultLogger?.LogCritical(exception,
            "Unhandled exception escaped to the runtime (terminating: {IsTerminating}). This is almost " +
            "always a plugin throwing on a background thread, which IW4MAdmin cannot catch or recover from",
            e.IsTerminating);

        // there may be no logger yet
        Console.Error.WriteLine($"[FATAL] Unhandled exception: {exception}");
    }

    /// <summary>
    /// faulted tasks nobody awaited would go unnoticed otherwise
    /// </summary>
    public static void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();

        if (IsBlazorRenderTeardownNoise(e.Exception))
        {
            LogBlazorTeardown(e.Exception);
            return;
        }

        Utilities.DefaultLogger?.LogError(e.Exception,
            "Unobserved task exception (likely a plugin fire-and-forget that faulted); marking observed");
    }

    /// <summary>
    /// each one is only logged as debug, with a count every few minutes so that a sudden rise is still noticed
    /// </summary>
    private static void LogBlazorTeardown(AggregateException exception)
    {
        Utilities.DefaultLogger?.LogDebug(exception,
            "Blazor circuit-teardown task fault (benign framework race #62718); marked observed");

        int count;
        TimeSpan window;

        lock (TeardownSummaryLock)
        {
            _blazorTeardownFaultCount++;
            window = DateTime.UtcNow - _lastTeardownSummaryUtc;

            if (window < TeardownSummaryInterval)
            {
                return;
            }

            count = _blazorTeardownFaultCount;
            _blazorTeardownFaultCount = 0;
            _lastTeardownSummaryUtc = DateTime.UtcNow;
        }

        Utilities.DefaultLogger?.LogInformation(
            "Caught {Count} benign Blazor circuit-teardown faults (#62718) in the last {Minutes:F0}m; all marked observed",
            count, window.TotalMinutes);
    }

    /// <summary>
    /// closing or reloading a page while it renders makes Blazor itself throw one of these (dotnet/aspnetcore#62718).
    /// components of plugins run on the same stack, so the exception has to come from the framework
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
    /// if the first frame that isn't from System.* belongs to Microsoft.*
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
}
