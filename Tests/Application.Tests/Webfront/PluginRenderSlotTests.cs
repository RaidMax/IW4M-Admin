using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedLibraryCore.Dtos;
using WebCommon.Components.UI;
using WebCommon.Services;
using Xunit;

namespace Application.Tests.Webfront;

public class PluginRenderSlotTests
{
    [Fact]
    public async Task Without_providers_the_fallback_is_shown() => Assert.Equal("fallback;", await Render());

    [Fact]
    public async Task Several_providers_are_shown_in_order() =>
        Assert.Equal("second:server;first:server;",
            await Render(new Provider(typeof(First), 2, true), new Provider(typeof(Second), 1, true)));

    [Fact]
    public async Task A_provider_that_only_adds_keeps_the_fallback() =>
        Assert.Equal("fallback;first:server;", await Render(new Provider(typeof(First), 0, false)));

    [Fact]
    public async Task One_replacing_provider_is_enough_to_hide_the_fallback() =>
        Assert.Equal("first:server;second:server;",
            await Render(new Provider(typeof(First), 0, false), new Provider(typeof(Second), 1, true)));

    [Fact]
    public async Task Providers_of_other_slots_are_ignored() =>
        Assert.Equal("fallback;", await Render(new Provider(typeof(First), 0, true, "other")));

    private static async Task<string> Render(params IRenderSlotProvider[] providers)
    {
        var services = new ServiceCollection();
        foreach (var provider in providers)
        {
            services.AddSingleton(provider);
        }

        await using var serviceProvider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(serviceProvider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<PluginRenderSlot<ServerCardParams>>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Slot"] = RenderSlots.ServerCard,
                    ["Params"] = new ServerCardParams { Server = new ServerInfo { Name = "server" } },
                    ["ChildContent"] = (RenderFragment)(builder => builder.AddContent(0, "fallback;"))
                }));
            return string.Concat(output.ToHtmlString().Where(character => !char.IsWhiteSpace(character)));
        });
    }

    private sealed record Provider(Type ComponentType, int Order, bool ReplacesFallback, string? Slot = null)
        : IRenderSlotProvider
    {
        public string SlotName => Slot ?? RenderSlots.ServerCard.Name;
    }

    private abstract class Widget(string name) : ComponentBase
    {
        [Parameter] public ServerCardParams Model { get; set; } = null!;

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"{name}:{Model.Server.Name};");
    }

    private sealed class First() : Widget("first");

    private sealed class Second() : Widget("second");
}
