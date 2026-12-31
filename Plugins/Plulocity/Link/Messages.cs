using ProtoBuf;
using ProtoBuf.Meta;

namespace IW4MAdmin.Plugins.Plulocity.Link;

// The messages of link.proto, beside this file, but for those between the proxy and its agents only. That one explains
// them. It is a copy of the one in Plulocity, which it belongs to. A test compares the two.

public enum Kind { Unknown = 0, Hello = 1, State = 2, Event = 3, Command = 4, Result = 5, Alive = 6 }
public enum Arrival { Ordinary = 0, Moved = 1, Rescued = 2 }
public enum Reason { Quit = 0, TimedOut = 1, Kicked = 2, LeftForAnother = 3, NeverArrived = 4 }
public enum Outcome { Done = 0, Failed = 1, BrokenOff = 2, NotKnown = 3 }
public enum Cause { Other = 0, NotHere = 1, StillLoading = 2, NotYet = 3, LoadingMap = 4, ServerFull = 5, NoSuchSetting = 6 }
public enum Lane { Admin = 0, Moves = 1 }

[ProtoContract]
public sealed class Envelope
{
    [ProtoMember(1)] public Kind Kind { get; set; }
    [ProtoMember(2)] public string Server { get; set; } = "";
    [ProtoMember(3)] public uint Start { get; set; }
    [ProtoMember(4)] public ulong Sequence { get; set; }
    [ProtoMember(5)] public ulong Request { get; set; }
    [ProtoMember(6)] public string Type { get; set; } = "";
    [ProtoMember(7)] public byte[] Body { get; set; } = [];
    [ProtoMember(8)] public long At { get; set; }

    // Prepared once for all of them. If several networks were to do it at the same time, while they connect, the library
    // could get stuck, and its shared model is used by others too
    private static readonly RuntimeTypeModel Model = Prepare();

    private static RuntimeTypeModel Prepare()
    {
        var model = RuntimeTypeModel.Create();

        foreach (var type in typeof(Envelope).Assembly.GetTypes().Where(type => type.IsDefined(typeof(ProtoContractAttribute), false)))
        {
            model.Add(type, true);
        }

        model.CompileInPlace();
        return model;
    }

    public static Envelope Unpack(ReadOnlySpan<byte> message) => Model.Deserialize<Envelope>(message);

    public T Read<T>() => Model.Deserialize<T>(new ReadOnlySpan<byte>(Body));

    public static T Read<T>(byte[] body) => Model.Deserialize<T>(new ReadOnlySpan<byte>(body));

    public static byte[] Write<T>(T message)
    {
        using var stream = new MemoryStream();
        Model.Serialize(stream, message);
        return stream.ToArray();
    }
}

[ProtoContract]
public sealed class Hello
{
    [ProtoMember(1)] public uint Version { get; set; }
    [ProtoMember(2)] public string Secret { get; set; } = "";
    [ProtoMember(3)] public string Software { get; set; } = "";
    [ProtoMember(4)] public string Game { get; set; } = "";
    [ProtoMember(5)] public List<string> Can { get; set; } = [];
    [ProtoMember(6)] public List<Position> From { get; set; } = [];
    [ProtoMember(7)] public List<Position> Now { get; set; } = [];
    [ProtoMember(8)] public string Role { get; set; } = "";
    [ProtoMember(9)] public string Platform { get; set; } = "";
    [ProtoMember(10)] public bool WantsAgent { get; set; }
    [ProtoMember(11)] public Lane Lane { get; set; }
    [ProtoMember(12)] public string Network { get; set; } = "";
    [ProtoMember(13)] public string Address { get; set; } = "";
    [ProtoMember(14)] public long Clock { get; set; }
    [ProtoMember(15)] public bool Online { get; set; }
    [ProtoMember(16)] public string Build { get; set; } = "";
}

[ProtoContract]
public sealed class Position
{
    [ProtoMember(1)] public string Server { get; set; } = "";
    [ProtoMember(2)] public uint Start { get; set; }
    [ProtoMember(3)] public ulong Sequence { get; set; }
}

[ProtoContract]
public sealed class State
{
    [ProtoMember(1)] public string Map { get; set; } = "";
    [ProtoMember(2)] public string Mode { get; set; } = "";
    [ProtoMember(3)] public uint Slots { get; set; }
    [ProtoMember(4)] public string Hostname { get; set; } = "";
    [ProtoMember(5)] public List<Person> Players { get; set; } = [];
    [ProtoMember(6)] public uint Match { get; set; }
    [ProtoMember(7)] public bool MatchOver { get; set; }
    [ProtoMember(8)] public uint FreeSlots { get; set; }
    [ProtoMember(10)] public string More { get; set; } = "";
    [ProtoMember(11)] public string ProxyAddress { get; set; } = "";
    [ProtoMember(12)] public Dictionary<string, string> Dvars { get; set; } = [];
    [ProtoMember(13)] public bool Online { get; set; }
    [ProtoMember(14)] public bool Open { get; set; }
    [ProtoMember(15)] public bool First { get; set; }
    [ProtoMember(16)] public string Address { get; set; } = "";
    [ProtoMember(17)] public bool Unmanaged { get; set; }
    [ProtoMember(18)] public string Game { get; set; } = "";
    [ProtoMember(19)] public uint Round { get; set; }
    [ProtoMember(20)] public bool ChecksTickets { get; set; }
}

[ProtoContract]
public sealed class Person
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public string Id { get; set; } = "";
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public uint Slot { get; set; }
    [ProtoMember(5)] public bool Bot { get; set; }
    [ProtoMember(6)] public uint Ping { get; set; }
    [ProtoMember(7)] public int Score { get; set; }
    [ProtoMember(8)] public string Address { get; set; } = "";
    [ProtoMember(9)] public bool Arriving { get; set; }
    [ProtoMember(10)] public bool Emulated { get; set; }
    [ProtoMember(11, DataFormat = DataFormat.ZigZag)] public long Client { get; set; }
    [ProtoMember(12)] public bool Confirmed { get; set; }
    [ProtoMember(13)] public bool Muted { get; set; }
}

[ProtoContract]
public sealed class PlayerJoined
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public string Id { get; set; } = "";
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public uint Slot { get; set; }
    [ProtoMember(5)] public bool Bot { get; set; }
    [ProtoMember(6)] public Arrival How { get; set; }
    [ProtoMember(7)] public string From { get; set; } = "";
    [ProtoMember(8)] public string Address { get; set; } = "";
}

[ProtoContract]
public sealed class PlayerAddress
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public string Address { get; set; } = "";
}

[ProtoContract]
public sealed class PlayerRenamed
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
}

[ProtoContract]
public sealed class PlayerLeft
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public string Id { get; set; } = "";
    [ProtoMember(3)] public uint Slot { get; set; }
    [ProtoMember(4)] public Reason Why { get; set; }
}

[ProtoContract]
public sealed class LogLine
{
    [ProtoMember(1)] public byte[] Line { get; set; } = [];
}

/// <summary>"script", and the command "script.send"</summary>
[ProtoContract]
public sealed class ScriptMessage
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public string Channel { get; set; } = "";
    [ProtoMember(3)] public byte[] Text { get; set; } = [];
    [ProtoMember(4, DataFormat = DataFormat.ZigZag)] public long Client { get; set; }
}

/// <summary>"say", "exec" and "dvar.get" have a text first. That of "dvar.get" is a name</summary>
[ProtoContract]
public sealed class TextCommand
{
    [ProtoMember(1)] public byte[] Text { get; set; } = [];
    [ProtoMember(2)] public bool WantsOutput { get; set; }
}

[ProtoContract]
public sealed class SetDvar
{
    [ProtoMember(1)] public string Name { get; set; } = "";
    [ProtoMember(2)] public byte[] Value { get; set; } = [];
}

/// <summary>"tell" and "kick". "player.settings" has no text</summary>
[ProtoContract]
public sealed class PlayerCommand
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public byte[] Text { get; set; } = [];
}

/// <summary>What "player.settings" answers</summary>
[ProtoContract]
public sealed class PlayerSettings
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public Dictionary<string, string> Settings { get; set; } = [];
}

[ProtoContract]
public sealed class Move
{
    [ProtoMember(1)] public ulong Connection { get; set; }
    [ProtoMember(2)] public string Id { get; set; } = "";
    [ProtoMember(3)] public string To { get; set; } = "";
}

[ProtoContract]
public sealed class Result
{
    [ProtoMember(1)] public Outcome Outcome { get; set; }
    [ProtoMember(2)] public string Reason { get; set; } = "";
    [ProtoMember(3)] public byte[] Output { get; set; } = [];
    [ProtoMember(4)] public bool More { get; set; }
    [ProtoMember(5)] public bool Unreadable { get; set; }
    [ProtoMember(6)] public Cause Cause { get; set; }
}

[ProtoContract]
public sealed class Alive
{
    [ProtoMember(1)] public uint FrameAge { get; set; }
    [ProtoMember(2)] public bool Loading { get; set; }
    [ProtoMember(3)] public bool Busy { get; set; }
    [ProtoMember(4)] public long Clock { get; set; }
}

/// <summary>What the proxy itself tells of: "server.up", "server.down", "server.added" and "server.removed"</summary>
[ProtoContract]
public sealed class ServerChanged
{
    [ProtoMember(1)] public string Server { get; set; } = "";
}
