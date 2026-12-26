using SharedLibraryCore;

namespace IW4MAdmin.Plugins.Plulocity.Components;

internal static class Text
{
    public static string Loc(string key) => Utilities.CurrentLocalization?.LocalizationIndex?[key] ?? key;
}
