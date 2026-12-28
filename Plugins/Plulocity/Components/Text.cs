using SharedLibraryCore;

namespace IW4MAdmin.Plugins.Plulocity.Components;

internal static class Text
{
    /// <param name="key"></param>
    /// <param name="english">for a text that the translations may not have yet</param>
    public static string Loc(string key, string? english = null) =>
        Utilities.CurrentLocalization?.LocalizationIndex?[key] is { } text && (text != key || english is null) ? text : english ?? key;
}
