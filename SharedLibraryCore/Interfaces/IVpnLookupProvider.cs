using System.Text.Json;
using System.Text.Json.Serialization;

#nullable enable

namespace SharedLibraryCore.Interfaces;

/// <summary>
///     looks up whether an IP address belongs to a VPN or proxy, translating a specific
///     service's response into a <see cref="VpnLookupResult" />.
///     <para>
///     Providers are discovered from plugin files and selected by <see cref="INamedComponent.Name" />
///     in the VPN detection configuration. They should not throw for expected failures (timeouts,
///     rate limits, unparseable responses); return <see cref="VpnVerdict.Unknown" /> instead so the
///     caller can move on to the next provider.
///     </para>
/// </summary>
public interface IVpnLookupProvider : INamedComponent
{
    Task<VpnLookupResult> LookupAsync(VpnLookupRequest request, CancellationToken token);
}

/// <param name="IpAddress">the IP address to check</param>
/// <param name="Settings">
///     provider-specific settings from configuration (e.g. an API key), as written in the provider's
///     <c>Settings</c> object; read them with <see cref="GetSettings{TSettings}" />
/// </param>
// ReSharper disable once ClassNeverInstantiated.Global
public record VpnLookupRequest(string IpAddress, JsonElement Settings)
{
    private static readonly JsonSerializerOptions SettingsOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    ///     binds <see cref="Settings" /> to the provider's own settings type. Missing or null settings give a
    ///     default instance, so property initializers act as defaults; property names are case-insensitive and
    ///     numbers may be written as strings.
    /// </summary>
    public TSettings GetSettings<TSettings>() where TSettings : new() =>
        Settings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new TSettings()
            : Settings.Deserialize<TSettings>(SettingsOptions) ?? new TSettings();
}

/// <param name="Verdict">the outcome of the lookup</param>
/// <param name="Detail">optional diagnostic detail, such as an error or the raw classification</param>
public record VpnLookupResult(VpnVerdict Verdict, string? Detail = null)
{
    public static VpnLookupResult Unknown(string? detail = null) => new(VpnVerdict.Unknown, detail);
}

public enum VpnVerdict
{
    /// <summary>the provider could not reach a conclusion (error, rate limit, bad response)</summary>
    Unknown,

    /// <summary>the address is not a VPN or proxy</summary>
    Clean,

    /// <summary>the address is a VPN or proxy</summary>
    Vpn
}
