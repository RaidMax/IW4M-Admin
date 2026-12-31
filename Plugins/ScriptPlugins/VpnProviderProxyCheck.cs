#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.12.31.1-preview

using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;

/// <summary>
/// VPN lookup provider backed by the proxycheck.io v2 API. Works without an API key (small daily quota); set one
/// in the provider's Settings ({ "ApiKey": "..." }) for a larger quota and your own proxycheck.io custom rules.
/// Used by the VPN Detection plugin when "proxycheck" is listed in its Providers configuration.
/// </summary>
public class VpnProviderProxyCheck : IVpnLookupProvider, IDisposable
{
    private readonly HttpClient _httpClient = new();
    private readonly string _userAgent;

    public VpnProviderProxyCheck(ApplicationConfiguration appConfig)
    {
        _userAgent = $"IW4MAdmin-{appConfig.Id}";
    }

    public string Name => "proxycheck";

    public async Task<VpnLookupResult> LookupAsync(VpnLookupRequest request, CancellationToken token)
    {
        var settings = request.GetSettings<ProxyCheckSettings>();

        var url = $"https://proxycheck.io/v2/{Uri.EscapeDataString(request.IpAddress)}?vpn=1";
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            url += $"&key={Uri.EscapeDataString(settings.ApiKey)}";
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
        httpRequest.Headers.UserAgent.ParseAdd(_userAgent);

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

            // "ok" and "warning" (e.g. nearing the quota) both carry a result; "denied" and "error" do not
            var status = root.TryGetProperty("status", out var statusElement) ? statusElement.GetString() : null;
            if (status is not ("ok" or "warning"))
            {
                var message = root.TryGetProperty("message", out var messageElement)
                    ? messageElement.GetString()
                    : null;
                return VpnLookupResult.Unknown(message ?? body);
            }

            if (!root.TryGetProperty(request.IpAddress, out var result) || result.ValueKind != JsonValueKind.Object)
            {
                return VpnLookupResult.Unknown(body);
            }

            if (!result.TryGetProperty("proxy", out var proxy) || proxy.ValueKind != JsonValueKind.String)
            {
                return VpnLookupResult.Unknown(body);
            }

            // type is e.g. VPN, SOCKS5, TOR, or "Rule" when one of the key owner's custom rules matched
            var type = result.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;

            return string.Equals(proxy.GetString(), "yes", StringComparison.OrdinalIgnoreCase)
                ? new VpnLookupResult(VpnVerdict.Vpn, type)
                : new VpnLookupResult(VpnVerdict.Clean, type);
        }
        catch (JsonException)
        {
            return VpnLookupResult.Unknown(body);
        }
    }

    public void Dispose() => _httpClient.Dispose();
}

/// <summary>
/// Settings for the "proxycheck" provider, written in its Providers entry's Settings object.
/// </summary>
public class ProxyCheckSettings
{
    /// <summary>
    /// Optional API key from https://proxycheck.io/dashboard. Without one the free anonymous quota applies.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
}
