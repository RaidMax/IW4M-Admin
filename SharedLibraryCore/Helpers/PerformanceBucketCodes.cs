namespace SharedLibraryCore.Helpers;

/// <summary>
/// Normalizes codes of performance buckets. No code means the "default" bucket
/// </summary>
public static class PerformanceBucketCodes
{
    public const string Default = "default";

    /// <summary>True when <paramref name="code"/> represents the default bucket
    /// (null, empty, or the literal "default" in any casing).</summary>
    public static bool IsDefault(string code) =>
        string.IsNullOrEmpty(code) || string.Equals(code, Default, System.StringComparison.OrdinalIgnoreCase);

    /// <summary>Lower-cases the code (the DB writer in IW4MServer normalises on insert)
    /// and collapses null/empty to <see cref="Default"/>. All cache keys, DB filter
    /// values, and writer FK lookups must run through this.</summary>
    public static string Normalize(string code) =>
        string.IsNullOrEmpty(code) ? Default : code.ToLowerInvariant();
}
