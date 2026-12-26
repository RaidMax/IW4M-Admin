using System.Text.Json;
using System.Text.Json.Serialization;

namespace IW4MAdmin.Plugins.Plulocity;

public class PlulocityConfiguration
{
    /// <summary>Kept in the file, for whoever edits it</summary>
    public string Help { get; set; } =
        "List networks here to monitor their real servers and show them as one card. Do not add the network itself to " +
        "IW4MAdmin's servers as well, or everyone counts twice. Each network needs Address (its admin view, such as " +
        "10.0.0.1:28952) and Password (that of the view). With ServerPassword, the RCON password of its servers, " +
        "IW4MAdmin monitors all of them by itself. Without it, only those that are in IW4MAdmin's own settings, and " +
        "bans do not hold on the others. Servers is optional: the name of a server in the network, then its address if " +
        "IW4MAdmin reaches it by another one than the proxy, such as \"hub\": \"hub:28960\". Or details, named as for " +
        "IW4MAdmin's servers: \"hub\": { \"Address\": \"hub:28960\", \"Password\": \"\", \"PerformanceBucketCode\": \"\", " +
        "\"Rules\": [] }. Statistics belong to an address, so give the old one to keep them. Changes to this file apply " +
        "while IW4MAdmin runs. In a container, mount its folder rather than the file alone, or they are not noticed.";

    public NetworkConfiguration[] Networks { get; set; } = [];
}

/// <summary>A network whose servers are monitored themselves</summary>
public class NetworkConfiguration
{
    /// <summary>Address and port of the network's admin view</summary>
    public string Address { get; set; } = "";

    public string Password { get; set; } = "";

    /// <summary>RCON password of its servers. With it they are monitored without being in IW4MAdmin's settings</summary>
    public string ServerPassword { get; set; } = "";

    /// <summary>Name of the RCON parser for the servers. Empty for the usual one of the game</summary>
    public string Parser { get; set; } = "";

    /// <summary>What there is to say about single servers, by their names in the network</summary>
    [JsonConverter(typeof(NetworkServersConverter))]
    public Dictionary<string, NetworkServerConfiguration> Servers { get; set; } = [];

    /// <summary>If any of its servers can be monitored without being in IW4MAdmin's settings</summary>
    [JsonIgnore]
    public bool AddsServers => !string.IsNullOrEmpty(ServerPassword) ||
                               (Servers?.Values.Any(server => !string.IsNullOrEmpty(server.Password)) ?? false);
}

/// <summary>Details of a server in a network. All are optional, and named as in IW4MAdmin's own settings</summary>
public class NetworkServerConfiguration
{
    /// <summary>Where IW4MAdmin monitors it, if that is not where the proxy reaches it</summary>
    public string? Address { get; set; }

    /// <summary>If it has another one than the rest</summary>
    public string? Password { get; set; }

    public string? CustomHostname { get; set; }
    public string? PerformanceBucketCode { get; set; }
    public string[]? Rules { get; set; }
    public string[]? AutoMessages { get; set; }
    public int ReservedSlotNumber { get; set; }

    /// <summary>Where its log is, if it should not come from the proxy</summary>
    public string? ManualLogPath { get; set; }

    public Uri? GameLogServerUrl { get; set; }
}

/// <summary>Takes just an address in place of the details</summary>
public class NetworkServersConverter : JsonConverter<Dictionary<string, NetworkServerConfiguration>>
{
    private static readonly JsonSerializerOptions Written = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    public override Dictionary<string, NetworkServerConfiguration> Read(ref Utf8JsonReader reader, Type type,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.EnumerateObject().ToDictionary(server => server.Name,
            server => server.Value.ValueKind == JsonValueKind.String
                ? new NetworkServerConfiguration { Address = server.Value.GetString() }
                : server.Value.Deserialize<NetworkServerConfiguration>() ?? new NetworkServerConfiguration());
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, NetworkServerConfiguration> servers,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        foreach (var (name, server) in servers)
        {
            writer.WritePropertyName(name);
            var details = JsonSerializer.SerializeToElement(server, Written);

            if (details.EnumerateObject().All(detail => detail.Name == nameof(server.Address)))
            {
                writer.WriteStringValue(server.Address);
            }
            else
            {
                details.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
