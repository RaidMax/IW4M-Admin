using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using IW4MAdmin.Plugins.Plulocity.Link;
using Xunit;

namespace Plulocity.Tests;

/// <summary>A Plulocity proxy as tools see it, over TLS, with servers that are only what a test says.</summary>
internal sealed class FakeNetwork : IDisposable
{
    public sealed class FakeServer
    {
        public required string Name { get; init; }
        public required State State { get; set; }
        public uint Start { get; set; } = 1_800_000_000;
        public ulong Sequence { get; set; }
        /// <summary>How far the clock of its machine is off</summary>
        public TimeSpan ClockAhead { get; set; }
    }

    private const string Secret = "a-secret";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentDictionary<SslStream, Hello> _tools = new();
    private readonly Lock _lock = new();

    public List<FakeServer> Servers { get; }
    public string Role { get; set; } = "run";
    public string Address { get; set; } = "203.0.113.5:29850";
    public ConcurrentQueue<(string Server, string Type, Envelope Message)> Received { get; } = new();
    public Func<Envelope, Result> Answer { get; set; } = _ => new Result();
    public int Port { get; }
    public string Fingerprint { get; }
    public string Line => $"plulocity://127.0.0.1:{Port}/{Fingerprint}.{Secret}";

    /// <summary>Where each tool that connected said it was</summary>
    public ConcurrentQueue<Hello> Came { get; } = new();

    public FakeNetwork(params (string Name, int Port)[] servers)
    {
        Servers = servers.Select((server, i) => new FakeServer
        {
            Name = server.Name,
            State = new State
            {
                Map = "mp_raid", Mode = "tdm", Slots = 18, Hostname = server.Name, Online = true, Open = true, First = i == 0,
                Address = $"127.0.0.1:{server.Port}", Game = "t6mp"
            }
        }).ToList();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // long out of date, which must not matter
        using var made = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256).CreateSelfSigned(
            new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
        Fingerprint = Base64Url.EncodeToString(SHA256.HashData(_certificate.RawData));
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(() => ServeAsync(client));
            }
        });
    }

    public FakeServer this[string name] => Servers.Single(server => server.Name == name);

    private async Task ServeAsync(TcpClient client)
    {
        await using var stream = new SslStream(client.GetStream());

        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate });
            var hello = (await ReadAsync(stream)).Read<Hello>();

            if (hello.Secret != Secret)
            {
                return;
            }

            Came.Enqueue(hello);

            lock (_lock)
            {
                Write(stream, new Envelope { Kind = Kind.Hello, Body = Envelope.Write(new Hello { Version = 1, Software = "Fake 1", Network = "Net", Role = Role, Address = Address, Game = "t6mp" }) });
                foreach (var server in Servers) Write(stream, Describe(server));
                _tools[stream] = hello;
            }

            while (true)
            {
                var message = await ReadAsync(stream);

                if (message.Kind != Kind.Command)
                {
                    continue;
                }

                Received.Enqueue((message.Server, message.Type, message));
                var answer = Answer(message);
                lock (_lock) Write(stream, new Envelope { Kind = Kind.Result, Request = message.Request, Body = Envelope.Write(answer) });
            }
        }
        catch (Exception)
        {
            // gone
        }
        finally
        {
            _tools.TryRemove(stream, out _);
            client.Dispose();
        }
    }

    private static async Task<Envelope> ReadAsync(SslStream stream)
    {
        var head = new byte[4];
        await stream.ReadExactlyAsync(head);
        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(head)];
        await stream.ReadExactlyAsync(body);
        return Envelope.Unpack(body);
    }

    private static void Write(SslStream stream, Envelope message)
    {
        var body = Envelope.Write(message);
        var head = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(head, body.Length);
        stream.Write([.. head, .. body]);
    }

    private static Envelope Describe(FakeServer server) => new()
        { Kind = Kind.State, Server = server.Name, Start = server.Start, Sequence = server.Sequence, Body = Envelope.Write(server.State) };

    private void Tell(Envelope message)
    {
        lock (_lock)
        {
            foreach (var stream in _tools.Keys) Write(stream, message);
        }
    }

    /// <summary>Has everyone know what a server is like now</summary>
    public void Tell(string name, Action<State>? change = null)
    {
        change?.Invoke(this[name].State);
        Tell(Describe(this[name]));
    }

    public void TellClock(string name, TimeSpan ahead)
    {
        this[name].ClockAhead = ahead;
        Tell(new Envelope { Kind = Kind.Alive, Server = name, Body = Envelope.Write(new Alive { Clock = (DateTimeOffset.UtcNow + ahead).ToUnixTimeMilliseconds() }) });
    }

    /// <param name="name">of the server</param>
    /// <param name="type"></param>
    /// <param name="body"></param>
    /// <param name="age">how long ago it happened. When, is told by the server's own clock</param>
    public void Happen<T>(string name, string type, T body, TimeSpan age = default)
    {
        var server = this[name];
        Tell(new Envelope
        {
            Kind = Kind.Event, Server = name, Type = type, Start = server.Start, Sequence = ++server.Sequence, Body = Envelope.Write(body),
            At = (DateTimeOffset.UtcNow + server.ClockAhead - age).ToUnixTimeMilliseconds()
        });
    }

    public void Log(string name, string line, TimeSpan age = default) =>
        Happen(name, "log", new LogLine { Line = Encoding.Latin1.GetBytes(line) }, age);

    public void Add(string name, int port)
    {
        Servers.Add(new FakeServer { Name = name, State = new State { Slots = 18, Online = true, Open = true, Address = $"127.0.0.1:{port}", Game = "t6mp" } });
        Tell(name);
    }

    public void Remove(string name)
    {
        Servers.RemoveAll(server => server.Name == name);
        Tell(new Envelope { Kind = Kind.Event, Type = "server.removed", Start = 1, Sequence = 1, Body = Envelope.Write(new ServerChanged { Server = name }) });
    }

    /// <summary>Hangs up on everyone, who come back by themselves</summary>
    public void Cut()
    {
        foreach (var stream in _tools.Keys) stream.Dispose();
    }

    public void Dispose()
    {
        _listener.Stop();
        Cut();
    }

    public static async Task Until(Func<bool> condition, string what = "")
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), what);
    }
}
