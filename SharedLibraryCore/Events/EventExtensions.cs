using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharedLibraryCore.Helpers;

namespace SharedLibraryCore.Events;

public static class EventExtensions
{
    public static Task InvokeAsync<TEventType>(this Func<TEventType, CancellationToken, Task> function,
        TEventType eventArgType, CancellationToken token)
    {
        if (function is null)
        {
            return Task.CompletedTask;
        }

        return Task.WhenAll(function.GetInvocationList().Cast<Func<TEventType, CancellationToken, Task>>()
            .Select(x => RunHandler(x, eventArgType, token)));
    }

    private static async Task RunHandler<TEventType>(Func<TEventType, CancellationToken, Task> handler,
        TEventType eventArgType, CancellationToken token)
    {
        if (token == CancellationToken.None)
        {
            try
            {
                // special case to allow tasks like request after delay to run longer
                await handler(eventArgType, token);
            }
            catch (Exception ex)
            {
                Utilities.DefaultLogger?.LogError(ex, "Handler for event type {EventType} failed", typeof(TEventType).Name);
            }

            return;
        }

        using var timeoutToken = new CancellationTokenSource(Utilities.DefaultCommandTimeout);
        using var tokenSource =
            CancellationTokenSource.CreateLinkedTokenSource(token, timeoutToken.Token);

        try
        {
            await handler(eventArgType, tokenSource.Token);
        }
        catch (Exception ex) when (PluginApiCompatibility.IsMissingApiException(ex))
        {
            // a plugin handler called API that doesn't exist in this (older) IW4MAdmin; soft-fail
            // and tell the user once instead of silently doing nothing
            PluginApiCompatibility.NotifyNewerApiRequired(handler.Method.DeclaringType?.Assembly);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            Utilities.DefaultLogger?.LogError(ex, "Handler for event type {EventType} failed. Timed out: {TimedOut}",
                typeof(TEventType).Name, timeoutToken.IsCancellationRequested);
        }
    }
}
