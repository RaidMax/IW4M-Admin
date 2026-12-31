#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.12.31.1-preview

using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;

/// <summary>
/// VPN lookup provider backed by the xdefcon proxy check API (no API key required).
/// Used by the VPN Detection plugin when "xdefcon" is listed in its Providers configuration.
/// </summary>
public class VpnProviderXdefcon : IVpnLookupProvider, IDisposable
{
    private readonly HttpClient _httpClient = new();
    private readonly string _userAgent;

    public VpnProviderXdefcon(ApplicationConfiguration appConfig)
    {
        _userAgent = $"IW4MAdmin-{appConfig.Id}";
    }

    public string Name => "xdefcon";

    public async Task<VpnLookupResult> LookupAsync(VpnLookupRequest request, CancellationToken token)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.xdefcon.com/proxy/check/?ip={Uri.EscapeDataString(request.IpAddress)}");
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

            if (!root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
            {
                return VpnLookupResult.Unknown(body);
            }

            return root.TryGetProperty("proxy", out var proxy) && proxy.ValueKind == JsonValueKind.True
                ? new VpnLookupResult(VpnVerdict.Vpn)
                : new VpnLookupResult(VpnVerdict.Clean);
        }
        catch (JsonException)
        {
            return VpnLookupResult.Unknown(body);
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
