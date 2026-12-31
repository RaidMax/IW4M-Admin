using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using IW4MAdmin.Application.Plugin;
using Refit;
using SharedLibraryCore.Helpers;

namespace IW4MAdmin.Application.API.Master;

public class AuthenticationId
{
    [JsonPropertyName("id")] public string Id { get; set; }
}

public class TokenId
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; }
}

public class VersionInfo
{
    [JsonPropertyName("current-version-stable")]
    [JsonConverter(typeof(BuildNumberJsonConverter))]
    public BuildNumber CurrentVersionStable { get; set; }

    [JsonPropertyName("current-version-prerelease")]
    [JsonConverter(typeof(BuildNumberJsonConverter))]
    public BuildNumber CurrentVersionPrerelease { get; set; }
}

public class ResultMessage
{
    [JsonPropertyName("message")] public string Message { get; set; }
}

public class PluginSubscriptionContent
{
    public string Content { get; set; }
    public PluginType Type { get; set; }

    /// <summary>File name the plugin was published with. Only sent by newer stores.</summary>
    public string Name { get; set; }
}

/// <summary>
/// Defines the capabilities of the master API
/// </summary>
[Headers("User-Agent: IW4MAdmin-RestEase")]
public interface IMasterApi
{
    [Post("/authenticate")]
    Task<TokenId> Authenticate([Body] AuthenticationId Id);

    [Post("/instance/")]
    Task<IApiResponse<ResultMessage>> AddInstance([Body] ApiInstance instance, [Header("Authorization")] string authorization);

    [Put("/instance/{id}")]
    Task<IApiResponse<ResultMessage>> UpdateInstance(string id, [Body] ApiInstance instance, [Header("Authorization")] string authorization);

    [Get("/version/{apiVersion}")]
    Task<VersionInfo> GetVersion(int apiVersion);

    [Get("/localization")]
    Task<List<SharedLibraryCore.Localization.Layout>> GetLocalization();

    [Get("/localization/{languageTag}")]
    Task<SharedLibraryCore.Localization.Layout> GetLocalization(string languageTag);

    [Get("/geolocation/{ip}")]
    Task<SharedLibraryCore.Dtos.GeoLocationDetails> GetGeoLocation(string ip, [Query] string lang,
        [Header("X-Instance-Id")] string instanceId, CancellationToken token = default);

    // the store only sends .cs plugins to instances that say they can load them, so that subscribers on older
    // versions can be told to update instead of silently getting nothing. This is a header because the
    // master's redirect to the store drops query parameters it doesn't know about
    [Get("/plugin_subscriptions")]
    [Headers("X-Plugin-Capabilities: CSharpScript")]
    Task<IEnumerable<PluginSubscriptionContent>> GetPluginSubscription([Query] string instance_id,
        [Query] string subscription_id);
}
