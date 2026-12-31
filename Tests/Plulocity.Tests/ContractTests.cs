using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using IW4MAdmin.Plugins.Plulocity.Link;
using ProtoBuf;
using Xunit;

namespace Plulocity.Tests;

/// <summary>The classes for the messages against link.proto, which says what is on the wire.</summary>
public class ContractTests
{
    private sealed record Field(int Number, string Type, string Name);

    // these have the same form, so they share a class
    private static readonly Dictionary<string, Type> Shared = new()
    {
        ["Say"] = typeof(TextCommand), ["Exec"] = typeof(TextCommand), ["GetDvar"] = typeof(TextCommand),
        ["Tell"] = typeof(PlayerCommand), ["Kick"] = typeof(PlayerCommand), ["AskSettings"] = typeof(PlayerCommand)
    };

    private static readonly string[] BetweenProxyAndAgents = ["Ask", "Copy", "Change", "CheckTicket", "CheckedTicket", "ExpectLogin", "Typed", "Answered"];

    private static readonly List<(string Kind, string Name, string Body)> Blocks = Regex.Matches(
            Regex.Replace(File.ReadAllText(Path.Combine(Check.RepositoryRoot, "Plugins", "Plulocity", "Link", "link.proto")), "//.*", ""),
            @"\b(message|enum)\s+(\w+)\s*\{([^}]*)\}")
        .Select(block => (block.Groups[1].Value, block.Groups[2].Value, block.Groups[3].Value)).ToList();

    private static List<Field> FieldsOf(string body) => Regex.Matches(body, @"((?:optional |repeated )?(?:map<string, string>|\w+))\s+(\w+)\s*=\s*(\d+)\s*;")
        .Select(field => new Field(int.Parse(field.Groups[3].Value), field.Groups[1].Value, field.Groups[2].Value.Replace("_", "").ToLowerInvariant())).ToList();

    private static List<Field> FieldsOf(Type type) => type.GetProperties().Select(property =>
    {
        var member = property.GetCustomAttribute<ProtoMemberAttribute>()!;
        return new Field(member.Tag, TypeOf(property.PropertyType, member.DataFormat), property.Name.ToLowerInvariant());
    }).ToList();

    private static string TypeOf(Type type, DataFormat format) => type switch
    {
        _ when type == typeof(string) => "string",
        _ when type == typeof(byte[]) => "bytes",
        _ when type == typeof(bool) => "bool",
        _ when type == typeof(uint) => "uint32",
        _ when type == typeof(ulong) => "uint64",
        _ when type == typeof(int) => format == DataFormat.ZigZag ? "sint32" : "int32",
        _ when type == typeof(long) => format == DataFormat.ZigZag ? "sint64" : "int64",
        _ when type == typeof(Dictionary<string, string>) => "map<string, string>",
        _ when type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) => $"repeated {TypeOf(type.GetGenericArguments()[0], format)}",
        _ => type.Name
    };

    private static Type ClassOf(string name) => typeof(Envelope).Assembly.GetType($"{typeof(Envelope).Namespace}.{name}", true)!;

    [Fact]
    public void Messages_have_the_fields_of_the_contract()
    {
        var messages = Blocks.Where(block => block.Kind == "message" && !BetweenProxyAndAgents.Contains(block.Name)).ToList();
        Assert.True(messages.Count > 20);

        foreach (var (_, name, body) in messages.Where(message => !Shared.ContainsKey(message.Name)))
        {
            Assert.Equal((name, string.Join('\n', FieldsOf(body).OrderBy(field => field.Number))),
                (name, string.Join('\n', FieldsOf(ClassOf(name)).OrderBy(field => field.Number))));
        }

        foreach (var (_, name, body) in messages.Where(message => Shared.ContainsKey(message.Name)))
        {
            var known = FieldsOf(Shared[name]).ToDictionary(field => field.Number, field => field.Type);
            // text is the same on the wire either way
            Assert.All(FieldsOf(body), field => Assert.Equal((name, field.Type.Replace("string", "bytes")), (name, known[field.Number])));
        }

        var classes = typeof(Envelope).Assembly.GetTypes().Where(type => type.IsDefined(typeof(ProtoContractAttribute))).ToList();
        Assert.Empty(classes.Except(Shared.Values).Select(type => type.Name).Except(messages.Select(message => message.Name)));
        // what was not sent is empty, and never null
        Assert.All(classes, type => Assert.All(type.GetProperties(), property =>
            Assert.True(property.GetValue(Activator.CreateInstance(type)) switch { null => false, string text => text == "", ICollection items => items.Count == 0, var value => value.Equals(Activator.CreateInstance(property.PropertyType)) }, $"{type.Name}.{property.Name}")));
    }

    [Fact]
    public void Enums_have_the_values_of_the_contract()
    {
        var enums = Blocks.Where(block => block.Kind == "enum").ToList();
        Assert.Equal(6, enums.Count);

        foreach (var (_, name, body) in enums)
        {
            var type = ClassOf(name);
            Assert.Equal(Regex.Matches(body, @"(\w+)\s*=\s*(\d+)").Select(value => $"{name} {value.Groups[1].Value.Replace("_", "")} {value.Groups[2].Value}"),
                Enum.GetValues(type).Cast<object>().Select(value => $"{name} {value.ToString()!.ToUpperInvariant()} {(int)value}"));
        }
    }

    /// <summary>Written down by hand, so that it does not depend on how either file is read.</summary>
    [Fact]
    public void Reads_and_writes_the_bytes_of_the_contract()
    {
        byte[] person = [0x08, 5, 0x12, 2, (byte)'7', (byte)'0', 0x1A, 3, (byte)'A', (byte)'n', (byte)'n', 0x20, 2, 0x42, 0, 0x58, 3, 0x60, 1, 0x68, 1];
        var read = Envelope.Read<Person>(person);
        Assert.Equal((5ul, "70", "Ann", 2u, -2L, true, true), (read.Connection, read.Id, read.Name, read.Slot, read.Client, read.Confirmed, read.Muted));
        Assert.Equal(person, Envelope.Write(read));

        var state = Envelope.Read<State>([0x2A, (byte)person.Length, .. person, 0x68, 1, 0x98, 0x01, 12]);
        Assert.Equal((true, 12u, true), (state.Online, state.Round, Assert.Single(state.Players).Confirmed));

        var renamed = Envelope.Read<PlayerRenamed>([0x08, 5, 0x12, 1, (byte)'B']);
        Assert.Equal((5ul, "B"), (renamed.Connection, renamed.Name));

        var result = Envelope.Read<Result>([0x08, 1, 0x30, 1]);
        Assert.Equal((Outcome.Failed, Cause.NotHere), (result.Outcome, result.Cause));
        Assert.Equal((Cause)99, Envelope.Read<Result>([0x30, 99]).Cause);

        Assert.Equal("6", Envelope.Read<Hello>([0x82, 0x01, 1, (byte)'6']).Build);
    }
}
