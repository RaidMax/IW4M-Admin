namespace IW4MAdmin.Plugins.Plulocity;

public class PlulocityConfiguration
{
    /// <summary>Kept in the file, for whoever edits it</summary>
    public string Help { get; set; } =
        "List networks here to monitor their real servers and show them as one card. Do not add the network itself to " +
        "IW4MAdmin's servers as well, or everyone counts twice. Monitor all of a network's servers: bans do not hold on " +
        "the others. Each network needs Address (its admin view, such as 10.0.0.1:28952), Password and Parser (as for a " +
        "server of that game). Servers is only needed if IW4MAdmin reaches a server by another address than the proxy " +
        "does: its name in the network, then its address as in IW4MAdmin's servers, such as \"hub\": \"hub:28960\".";

    public NetworkConfiguration[] Networks { get; set; } = [];
}

/// <summary>A network whose servers are monitored themselves</summary>
public class NetworkConfiguration
{
    /// <summary>Address and port of the network's admin view</summary>
    public string Address { get; set; } = "";

    public string Password { get; set; } = "";

    /// <summary>Name of the RCon parser, the same as for the servers</summary>
    public string Parser { get; set; } = "";

    /// <summary>Addresses that IW4MAdmin monitors servers at, by their names in the network</summary>
    public Dictionary<string, string> Servers { get; set; } = [];
}
