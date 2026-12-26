using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Security.Tests.Infrastructure;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using WebfrontCore.Components.UI.Display;
using WebfrontCore.Controllers.API.Models;
using WebfrontCore.Core.Services;
using Xunit;

namespace Security.Tests;

/// <summary>Interactions that are whole documents, such as server banners, are sent without Blazor's page around them.</summary>
public class RawInteractionDocumentTests
{
    private const string Page = "the page", Path = "/Interaction/Render/Banner?serverId=1";

    [Theory]
    [InlineData(InteractionType.RawContent, "<!DOCTYPE html><html></html>", true)]
    [InlineData(InteractionType.RawContent, "  \n<html lang=\"en\"></html>", true)]
    [InlineData(InteractionType.RawContent, "<div>part of a page</div>", false)]
    [InlineData(InteractionType.RawContent, "", false)]
    [InlineData(InteractionType.TemplateContent, "<html></html>", false)]
    public async Task Only_whole_documents_are_sent_by_themselves(InteractionType type, string content, bool byItself)
    {
        await using var app = await StartAsync(type, _ => content);
        using var response = await GetAsync(app, Path);
        Assert.Equal(byItself ? content : Page, await response.Content.ReadAsStringAsync());
        if (byItself) Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType!.ToString());
    }

    [Fact]
    public async Task The_interaction_gets_the_query()
    {
        await using var app = await StartAsync(InteractionType.RawContent, query => $"<html>{query["serverId"]}</html>");
        using var response = await GetAsync(app, Path);
        Assert.Equal("<html>1</html>", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_page_answers_when_the_interaction_fails()
    {
        await using var app = await StartAsync(InteractionType.RawContent, _ => throw new UnauthorizedAccessException());
        using var response = await GetAsync(app, Path);
        Assert.Equal(Page, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Who_may_not_see_the_page_does_not_get_the_document()
    {
        await using var app = await StartAsync(InteractionType.RawContent, _ => "<html>secret</html>", signInNeeded: true);
        using var response = await GetAsync(app, Path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.DoesNotContain("secret", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Other_pages_are_left_alone()
    {
        await using var app = await StartAsync(InteractionType.RawContent, _ => "<html></html>");
        using var response = await GetAsync(app, "/other/Banner");
        Assert.Equal("other", await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> GetAsync(WebApplication app, string path)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return await client.GetAsync(address + path);
    }

    private static async Task<WebApplication> StartAsync(InteractionType type,
        Func<Dictionary<string, string>, string> content, bool signInNeeded = false)
    {
        var registration = DispatchProxy.Create<IInteractionRegistration, Answers>();
        ((Answers)(object)registration).Answer = _ => Task.FromResult<IEnumerable<IInteractionData>>(
            [new InteractionData { InteractionId = "Banner", InteractionType = type }]);
        var data = DispatchProxy.Create<IWebfrontDataService, Answers>();
        ((Answers)(object)data).Answer = args => Task.FromResult<InteractionResponse?>(
            new InteractionResponse { Title = "", DisplayMeta = "", InteractionType = type.ToString(), Content = content((Dictionary<string, string>)args[1]!) });

        var builder = LoopbackHost.NewBuilder();
        LoopbackHost.AddWebfrontCookieAuthentication(builder.Services);
        builder.Services.AddSingleton(registration).AddSingleton(data);
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware(typeof(WebfrontCore.Program).Assembly
            .GetType("WebfrontCore.Core.Middleware.RawInteractionDocument", true)!);

        var page = app.MapGet("/Interaction/Render/{InteractionName}", () => Page)
            .WithMetadata(new ComponentTypeMetadata(typeof(Render)));
        if (signInNeeded) page.RequireAuthorization();
        app.MapGet("/other/{InteractionName}", () => "other");
        await app.StartAsync();
        return app;
    }

    public class Answers : DispatchProxy
    {
        public Func<object?[], object> Answer { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Answer(args!);
    }
}
