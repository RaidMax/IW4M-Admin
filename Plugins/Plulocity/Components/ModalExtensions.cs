using WebCommon.Services;

namespace IW4MAdmin.Plugins.Plulocity.Components;

internal static class ModalExtensions
{
    /// <summary>Modals open outside this plugin's markup, so they need its marker for its styles to apply</summary>
    public static void OpenForm<TForm>(this IModalService modal, string title,
        IReadOnlyDictionary<string, object> parameters) where TForm : CommandForm =>
        modal.OpenCustom(new ModalRequest(builder =>
        {
            builder.OpenElement(0, "div");
            builder.AddAttribute(1, "data-iw4m-plugin", "Plulocity");
            builder.AddAttribute(2, "style", "display:contents");
            builder.OpenComponent<TForm>(3);
            builder.AddMultipleAttributes(4, parameters);
            builder.CloseComponent();
            builder.CloseElement();
        }, title));
}
