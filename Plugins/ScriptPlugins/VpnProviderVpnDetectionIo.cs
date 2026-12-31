#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.12.31.1-preview

using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;

/// <summary>
/// VPN lookup provider backed by the VPNDetection API (https://vpndetection.io). Works without an API key; set a
/// free one in the provider's Settings ({ "ApiKey": "..." }) for the VPN flag.
/// Used by the VPN Detection plugin when "vpndetection" is listed in its Providers configuration.
/// Terms: https://vpndetection.io/terms - Privacy: https://vpndetection.io/privacy
/// </summary>
public class VpnProviderVpnDetectionIo : IVpnLookupProvider, IDisposable
{
    // every flag that gets a client kicked; is_relay (iCloud Private Relay and the like) is left out on purpose
    private static readonly string[] KickFlags = ["is_vpn", "is_tor", "is_resproxy", "is_dcproxy", "is_pubproxy"];

    private readonly HttpClient _httpClient = new();
    private readonly string _userAgent;

    public VpnProviderVpnDetectionIo(ApplicationConfiguration appConfig)
    {
        _userAgent = $"IW4MAdmin-{appConfig.Id}";
    }

    public string Name => "vpndetection";

    public async Task<VpnLookupResult> LookupAsync(VpnLookupRequest request, CancellationToken token)
    {
        var settings = request.GetSettings<VpnDetectionIoSettings>();

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.vpndetection.io/{Uri.EscapeDataString(request.IpAddress)}");
        httpRequest.Headers.UserAgent.ParseAdd(_userAgent);

        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }

        using var response = await _httpClient.SendAsync(httpRequest, token);
        var body = await response.Content.ReadAsStringAsync(token);

        if (!response.IsSuccessStatusCode)
        {
            return VpnLookupResult.Unknown($"HTTP {(int)response.StatusCode}: {body}");
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return VpnLookupResult.Unknown(body);
            }

            if (KickFlags.Any(flag => root.TryGetProperty(flag, out var value) && value.ValueKind == JsonValueKind.True))
            {
                return new VpnLookupResult(VpnVerdict.Vpn);
            }

            // without a key the VPN flag can be missing from the answer, which is no verdict
            return root.TryGetProperty("is_vpn", out var isVpn) && isVpn.ValueKind == JsonValueKind.False
                ? new VpnLookupResult(VpnVerdict.Clean)
                : VpnLookupResult.Unknown("no is_vpn in the answer; set an ApiKey for this provider");
        }
        catch (JsonException)
        {
            return VpnLookupResult.Unknown(body);
        }
    }

    public void Dispose() => _httpClient.Dispose();
}

/// <summary>
/// Settings for the "vpndetection" provider, written in its Providers entry's Settings object.
/// </summary>
public class VpnDetectionIoSettings
{
    /// <summary>
    /// Optional API key from https://app.vpndetection.io, sent as a Bearer token.
    /// Terms: https://vpndetection.io/terms - Privacy: https://vpndetection.io/privacy
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
}
