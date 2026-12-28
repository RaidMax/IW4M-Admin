using System.Text.Json;
using System.Text.Json.Serialization;

namespace IW4MAdmin.Plugins.Plulocity.Configuration;

public class PlulocityConfiguration
{
    /// <summary>Kept in the file, for whoever edits it</summary>
    public string Help { get; set; } =
        "List your Plulocity networks here. Each needs only Link: the line that the proxy's command \"<network> tools\" " +
        "shows, which starts with plulocity://. IW4MAdmin then monitors all servers of the network by itself, without " +
        "RCON passwords or log files, and shows them as one card. They must not be in IW4MAdmin's own settings as well. " +
        "Servers is optional and has details for single servers, by their names in the network: \"hub\": { " +
        "\"PerformanceBucketCode\": \"\", \"CustomHostname\": \"\", \"Rules\": [], \"AutoMessages\": [] }. Statistics belong to the " +
        "address that the proxy has for a server. To keep those from before, give the old one: \"hub\": \"10.0.0.1:28960\". " +
        "Changes to this file apply while IW4MAdmin runs. In a container, mount its folder rather than the file alone, " +
        "or they are not noticed. The line is a secret, as whoever has it controls the servers.";

    public NetworkConfiguration[] Networks { get; set; } = [];
}

/// <summary>A network whose servers are monitored themselves</summary>
public class NetworkConfiguration
{
    /// <summary>The line that the proxy shows for tools. A secret</summary>
    public string Link { get; set; } = "";

    /// <summary>Name of the parser for the servers' log and texts. Empty for the usual one of the game</summary>
    public string Parser { get; set; } = "";

    /// <summary>What there is to say about single servers, by their names in the network</summary>
    [JsonConverter(typeof(NetworkServersConverter))]
    public Dictionary<string, NetworkServerConfiguration> Servers { get; set; } = [];
}

/// <summary>Details of a server in a network. All are optional, and named as in IW4MAdmin's own settings</summary>
public class NetworkServerConfiguration
{
    /// <summary>
    /// What IW4MAdmin knows it by, if that is not to be the address that the proxy has for it. It never connects there
    /// </summary>
    public string? Address { get; set; }

    public string? CustomHostname { get; set; }
    public string? PerformanceBucketCode { get; set; }
    public string[]? Rules { get; set; }
    public string[]? AutoMessages { get; set; }
    public int ReservedSlotNumber { get; set; }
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
