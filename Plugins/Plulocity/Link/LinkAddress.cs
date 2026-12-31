using System.Diagnostics.CodeAnalysis;

namespace IW4MAdmin.Plugins.Plulocity.Link;

/// <summary>
/// The line that a proxy shows for tools: <c>plulocity://address:port/fingerprint.secret</c>. There can be several after
/// commas while the proxy's key is being changed. The one that fits is used.
/// </summary>
/// <param name="Host">where the proxy listens for tools</param>
/// <param name="Port">as well</param>
/// <param name="Keys">what the proxy shows, and what to answer it</param>
public sealed record LinkAddress(string Host, int Port, IReadOnlyDictionary<string, string> Keys)
{
    private const string Scheme = "plulocity://";
    private const int FingerprintLength = 43;

    /// <summary>Without any of the secrets, for logs</summary>
    public override string ToString() => $"{Host}:{Port}";

    public static bool TryParse(string? text, [NotNullWhen(true)] out LinkAddress? address)
    {
        address = null;
        var keys = new Dictionary<string, string>();
        (string Host, int Port)? at = null;

        foreach (var line in (text ?? "").Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ||
                line[Scheme.Length..].TrimEnd('/').Split('/') is not [var where, var key] ||
                where.LastIndexOf(':') is not (> 0 and var colon) || !ushort.TryParse(where[(colon + 1)..], out var port) ||
                key.Split('.') is not [{ Length: FingerprintLength } fingerprint, { Length: > 0 } secret])
            {
                return false;
            }

            at ??= (where[..colon], port);
            keys[fingerprint] = secret;
        }

        if (at is null)
        {
            return false;
        }

        address = new LinkAddress(at.Value.Host, at.Value.Port, keys);
        return true;
    }
}
