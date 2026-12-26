using Microsoft.AspNetCore.Components.Endpoints;
using SharedLibraryCore.Interfaces;
using WebfrontCore.Components.UI.Display;
using WebfrontCore.Core.Services;

namespace WebfrontCore.Core.Middleware;

/// <summary>
/// Answers with the interaction itself where it is a whole HTML document, such as a server banner. Within the
/// <see cref="Render"/> page its html and body tags would close those of the page early, so Blazor could not start,
/// and whoever embeds it would load the webfront's scripts and hold a connection for nothing.
/// Everything else goes on to the page. Has to run after authorization, which is that of the page.
/// </summary>
internal class RawInteractionDocument(RequestDelegate next, ILogger<RawInteractionDocument> logger)
{
    public async Task Invoke(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) ||
            context.GetEndpoint()?.Metadata.GetMetadata<ComponentTypeMetadata>()?.Type != typeof(Render) ||
            context.GetRouteValue(nameof(Render.InteractionName)) is not string interactionName ||
            await GetDocument(context, interactionName) is not { } document)
        {
            await next(context);
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache, no-store, max-age=0";
        await context.Response.WriteAsync(document, context.RequestAborted);
    }

    private async Task<string?> GetDocument(HttpContext context, string interactionName)
    {
        try
        {
            var registration = context.RequestServices.GetRequiredService<IInteractionRegistration>();
            var interaction = (await registration.GetInteractions(interactionName, token: context.RequestAborted))
                .FirstOrDefault();

            // asked first, as running the others here would run them once more than the page does
            if (interaction?.InteractionType != InteractionType.RawContent)
            {
                return null;
            }

            var query = context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
            var response = await context.RequestServices.GetRequiredService<IWebfrontDataService>()
                .GetInteractionAsync(interactionName, query);
            return IsDocument(response?.Content) ? response!.Content : null;
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not render {Interaction} by itself", interactionName);
            return null; // the page knows how to show what is wrong
        }
    }

    private static bool IsDocument(string? content)
    {
        var start = content.AsSpan().TrimStart();
        return start.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
               start.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }
}
