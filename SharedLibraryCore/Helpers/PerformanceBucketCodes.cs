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

    /// <summary>The code in lower case as it is stored, or <see cref="Default"/> if there is none.
    /// Needed before a code is compared, looked up or used as a cache key.</summary>
    public static string Normalize(string code) =>
        string.IsNullOrEmpty(code) ? Default : code.ToLowerInvariant();
}
