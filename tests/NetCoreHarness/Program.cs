using System.Diagnostics;
using System.Text;
using SilverPinesCoop.Net;
using SilverPinesCoop.Net.Core;
using SilverPinesCoop.Net.Transports;

// Offline checks for the Vespera-style network core (SpscQueue, NetBridge, CoopSession, LoopbackTransport,
// LocalUdpTransport). No game, Unity or Steam: run with
//   dotnet run --project tests/NetCoreHarness/NetCoreHarness.csproj -c Release

var verbose = args.Contains("-v");
NetLog.Info = s => { if (verbose) Console.WriteLine("  info: " + s); };
NetLog.Warning = s => { if (verbose) Console.WriteLine("  warn: " + s); };
NetLog.Error = s => Console.WriteLine("  error: " + s);

var tests = new (string Name, Action Body)[]
{
    ("spsc ring keeps FIFO order and its bound", SpscBasics),
    ("spsc ring moves 1M items across threads in order", SpscThreaded),
    ("session handshake over loopback: peers, Hello, host, partner", Handshake),
    ("Hello and ChangeRoom bytes match the 0.7.0 wire format", WireFormat),
    ("checkpoint compatibility needs same protocol, mod and game", Compatibility),
    ("ChangeRoom reaches the peer with the story flag", ChangeRoom),
    ("typed dispatch: handler, wrong channel, unknown type, truncated", Dispatch),
    ("peer shutdown raises PeerLeft and clears Connected", Disconnect),
    ("impaired loopback drops unreliable only", Impairment),
    ("async bridge: 20k reliable messages in order through the network thread", AsyncBridgeOrder),
    ("async bridge: tiny inbound ring spills to backlog, nothing lost", AsyncBackpressure),
    ("session reset raises PeerLeft for every peer", SessionReset),
    ("UDP link: discovery by traffic, handshake, ordered reliable, timeout", UdpLink),
};

var passed = 0;
foreach (var (name, body) in tests)
{
    var sw = Stopwatch.StartNew();
    try
    {
        body();
        passed++;
        Console.WriteLine($"PASS {name} ({sw.ElapsedMilliseconds} ms)");
    }
    catch (Exception e)
    {
        Console.WriteLine($"FAIL {name}: {e.Message}");
        if (verbose)
            Console.WriteLine(e);
    }
}
Console.WriteLine($"{passed}/{tests.Length} passed");
return passed == tests.Length ? 0 : 1;

// ---------------------------------------------------------------------- tests

static void SpscBasics()
{
    var q = new SpscQueue<int>(5);
    Check(q.Capacity == 8, "capacity rounds to 8");
    for (var i = 0; i < 8; i++)
        Check(q.TryEnqueue(i), "enqueue within capacity");
    Check(!q.TryEnqueue(99), "full ring refuses");
    for (var i = 0; i < 8; i++)
        Check(q.TryDequeue(out var v) && v == i, "FIFO");
    Check(!q.TryDequeue(out _), "empty ring");
}

static void SpscThreaded()
{
    const int n = 1_000_000;
    var q = new SpscQueue<int>(1024);
    var producer = new Thread(() =>
    {
        for (var i = 0; i < n; i++)
            while (!q.TryEnqueue(i))
                Thread.SpinWait(8);
    });
    producer.Start();
    var expected = 0;
    var sw = Stopwatch.StartNew();
    while (expected < n)
    {
        if (q.TryDequeue(out var v))
        {
            if (v != expected)
                throw new Exception($"order: got {v}, want {expected}");
            expected++;
        }
        else if (sw.ElapsedMilliseconds > 20_000)
            throw new Exception("timed out");
    }
    producer.Join();
    Check(sw.ElapsedMilliseconds < 5_000, $"throughput ({sw.ElapsedMilliseconds} ms for 1M)");
}

static void Handshake()
{
    var hub = new LoopbackHub();
    using var a = new Node(hub);
    using var b = new Node(hub);
    Pump(a, b);
    Check(a.Session.Connected && b.Session.Connected, "both connected");
    Check(a.Session.PartnerId == b.Id && b.Session.PartnerId == a.Id, "partners");
    Check(a.Session.IsHost && !b.Session.IsHost, "first endpoint hosts");
    Check(b.Session.HostId == a.Id, "client knows the host");
    Check(a.Session.Peers[b.Id].HelloReceived && b.Session.Peers[a.Id].HelloReceived, "Hello both ways");
    Check(a.Joined.SequenceEqual(new[] { b.Id }), "one PeerJoined");
    Check(a.Session.Metrics.Of(PacketType.Hello).Received == 1, "Hello counted");
}

static void WireFormat()
{
    var hub = new LoopbackHub();
    var raw = hub.Join();   // first endpoint: the host; no session, records the bytes
    using var a = new Node(hub, levelGuid: "guid-1");
    a.Session.SetLocalRoom("Assets/Scenes/Levels/Outskirts/Outskirts_Diner_Interior.unity", story: true);
    a.Session.Tick();   // connect event -> Hello
    a.Session.SetLocalRoom("Assets/Scenes/Levels/A.unity", story: true);
    var events = new List<NetEvent>();
    raw.Poll(events);
    var packets = events.Where(e => e.Type == NetEventType.Packet).ToList();
    Check(packets.Count == 2, $"Hello + ChangeRoom, got {packets.Count}");

    var room = "Assets/Scenes/Levels/Outskirts/Outskirts_Diner_Interior.unity";
    var hello = Bytes(w =>
    {
        w.Write((byte)PacketType.Hello);
        w.Write((ushort)6);
        w.Write("0.7.0");
        w.Write("1.0.test");
        w.Write(Fnv(room));
        w.Write(room);
        w.Write("guid-1");
    });
    Check(packets[0].Channel == 1 && packets[0].Data.SequenceEqual(hello), "Hello bytes");
    var change = Bytes(w =>
    {
        w.Write((byte)PacketType.ChangeRoom);
        w.Write(Fnv("Assets/Scenes/Levels/A.unity"));
        w.Write("Assets/Scenes/Levels/A.unity");
        w.Write("guid-1");
        w.Write((byte)1);
    });
    Check(packets[1].Channel == 1 && packets[1].Data.SequenceEqual(change), "ChangeRoom bytes");
    Check(Packets.ProtocolVersion == 6, "protocol unchanged by the refactor");
    foreach (var e in events)
        e.Release();
}

static void Compatibility()
{
    var hub = new LoopbackHub();
    using var a = new Node(hub);
    using var b = new Node(hub);
    Pump(a, b);
    Check(a.Session.CheckpointPeerCompatible && b.Session.CheckpointPeerCompatible, "same versions");

    var hub2 = new LoopbackHub();
    using var x = new Node(hub2);
    using var y = new Node(hub2, mod: "0.6.0");
    Pump(x, y);
    Check(!x.Session.CheckpointPeerCompatible, "mod mismatch");
    var hub3 = new LoopbackHub();
    using var p = new Node(hub3);
    using var q = new Node(hub3, game: "2.0");
    Pump(p, q);
    Check(!p.Session.CheckpointPeerCompatible && !q.Session.CheckpointPeerCompatible, "game mismatch");
}

static void ChangeRoom()
{
    var hub = new LoopbackHub();
    using var a = new Node(hub);
    using var b = new Node(hub);
    Pump(a, b);
    a.Session.SetLocalRoom("Assets/Scenes/Levels/Forest.unity", story: true);
    Pump(a, b);
    Check(b.Session.PeerRoomName(a.Id) == "Assets/Scenes/Levels/Forest.unity", "room name");
    Check(b.Session.PeerRoomHash(a.Id) == Packets.Hash("Assets/Scenes/Levels/Forest.unity"), "room hash");
    Check(b.Moves.Count == 1 && b.Moves[0] == (a.Id, 0u, true), "PeerChangedRoom(previous 0, story)");
    a.Session.SetLocalRoom("Assets/Scenes/Levels/Forest.unity", story: false);
    Pump(a, b);
    Check(b.Moves.Count == 1, "same room is not re-announced");
    Check(Packets.ShortRoom("Assets/Scenes/Levels/Forest.unity") == "Forest", "short name");
}

static void Dispatch()
{
    var hub = new LoopbackHub();
    using var a = new Node(hub);
    using var b = new Node(hub);
    Pump(a, b);
    var got = new List<(ulong, byte, string)>();
    b.Session.RegisterHandler(PacketType.PauseState, (peer, r) => got.Add((peer, r.ReadByte(), r.ReadString())));
    Check(a.Session.SendReliable(b.Id, PacketType.PauseState, w => { w.Write((byte)7); w.Write("x"); }), "send");
    Pump(a, b);
    Check(got.Count == 1 && got[0] == (a.Id, 7, "x"), "handler got the payload");

    // raw frames straight through the bridge, bypassing the session's own checks
    a.Bridge.Send(b.Id, 0, new[] { (byte)PacketType.PauseState, (byte)1 }, SendMode.Unreliable);   // reliable type on ch0
    a.Bridge.Send(b.Id, 1, new byte[] { 200, 1, 2 }, SendMode.Reliable);                           // unknown type
    a.Bridge.Send(b.Id, 1, new[] { (byte)PacketType.PauseState, (byte)1, (byte)5 }, SendMode.Reliable); // string cut short
    Pump(a, b);
    var m = b.Session.Metrics;
    Check(got.Count == 1, "nothing else reached the handler");
    Check(m.WrongChannelDropped == 1, $"wrong channel {m.WrongChannelDropped}");
    Check(m.UnhandledDropped == 1, $"unhandled {m.UnhandledDropped}");
    Check(m.MalformedDropped == 1, $"malformed {m.MalformedDropped}");
    Check(b.Session.Connected, "bad packets do not drop the peer");
    var threw = false;
    try
    {
        b.Session.RegisterHandler(PacketType.Hello, (_, _) => { });
    }
    catch (ArgumentException)
    {
        threw = true;
    }
    Check(threw, "Hello stays the session's");
}

static void Disconnect()
{
    var hub = new LoopbackHub();
    using var a = new Node(hub);
    using var b = new Node(hub);
    Pump(a, b);
    b.Transport.Shutdown();
    Pump(a, b);
    Check(!a.Session.Connected && a.Session.PartnerId == 0, "a alone");
    Check(a.Left.SequenceEqual(new[] { b.Id }), "PeerLeft once");
    Check(!a.Session.SendReliable(b.Id, PacketType.PauseState, w => w.Write((byte)0)), "send to a gone peer fails");
}

static void Impairment()
{
    var hub = new LoopbackHub(seed: 42) { UnreliableDropRate = 0.3 };
    using var a = new Node(hub);
    using var b = new Node(hub);
    Pump(a, b);
    var states = 0;
    var reliable = 0;
    b.Session.RegisterHandler(PacketType.PlayerState, (_, _) => states++);
    b.Session.RegisterHandler(PacketType.PauseState, (_, _) => reliable++);
    for (var i = 0; i < 2000; i++)
    {
        a.Session.BroadcastState(w => w.Write(i));
        a.Session.BroadcastReliable(PacketType.PauseState, w => w.Write((byte)0));
    }
    Pump(a, b);
    Check(reliable == 2000, $"all reliable arrive ({reliable})");
    Check(states is > 1250 and < 1550, $"about 70 % of unreliable arrive ({states})");
}

static void AsyncBridgeOrder()
{
    var hub = new LoopbackHub();
    using var a = new Node(hub, gameThread: false);
    using var b = new Node(hub, gameThread: false);
    WaitFor(() => { a.Session.Tick(); b.Session.Tick(); return a.Session.Connected && b.Session.Connected; }, "connect");
    Check(!a.Bridge.SyncMode, "network thread mode");
    const int n = 20_000;
    var next = 0;
    var ok = true;
    b.Session.RegisterHandler(PacketType.WorldEntry, (_, r) => { ok &= r.ReadInt32() == next; next++; });
    for (var i = 0; i < n; i++)
    {
        var v = i;
        while (!a.Session.SendReliable(b.Id, PacketType.WorldEntry, w => w.Write(v)))
            Thread.Yield();   // outbound ring full: the network thread drains it
    }
    WaitFor(() => { b.Session.Tick(); return next == n; }, $"delivery ({next}/{n})");
    Check(ok, "in order");
    Check(b.Bridge.Metrics.ReceiveToGame.Count > 0, "latency sampled");
    Check(a.Bridge.Metrics.Sent >= n, $"sent counter {a.Bridge.Metrics.Sent}");
}

static void AsyncBackpressure()
{
    var hub = new LoopbackHub();
    var ta = hub.Join(requiresGameThread: false);
    var tb = hub.Join(requiresGameThread: false);
    using var ba = new NetBridge(ta);
    using var bb = new NetBridge(tb, inboundCapacity: 4);
    ba.Start();
    bb.Start();
    const int n = 5000;
    for (var i = 0; i < n; i++)
        while (!ba.Send(tb.LocalPeer, 1, BitConverter.GetBytes(i), SendMode.Reliable))
            Thread.Yield();
    Thread.Sleep(200);   // let everything pile up behind the 4-slot ring
    var events = new List<NetEvent>();
    var packets = 0;
    var next = 0;
    var ordered = true;
    WaitFor(() =>
    {
        events.Clear();
        bb.Drain(events);
        foreach (var e in events)
        {
            if (e.Type == NetEventType.Packet)
            {
                ordered &= BitConverter.ToInt32(e.Data) == next;
                next++;
                packets++;
            }
            e.Release();
        }
        return packets == n;
    }, $"all {n} packets ({packets})");
    Check(ordered, "in order");
    Check(Interlocked.Read(ref bb.Metrics.InboundDropped) == 0, "nothing dropped");
    Check(bb.Metrics.InboundHighWater > 4, $"backlog used (high water {bb.Metrics.InboundHighWater})");
}

static void SessionReset()
{
    var hub = new LoopbackHub();
    using var a = new Node(hub);
    using var b = new Node(hub);
    using var c = new Node(hub);
    Pump(a, b, c);
    Check(a.Session.Peers.Count == 2 && a.Session.PartnerId == 0, "three players: no single partner");
    a.Session.Reset();
    Check(a.Left.Count == 2 && !a.Session.Connected, "PeerLeft for both");
}

static void UdpLink()
{
    var basePort = 41000 + Environment.ProcessId % 2000 * 2;
    var t1 = LocalUdpTransport.Open(basePort) ?? throw new Exception("bind copy 1");
    var t2 = LocalUdpTransport.Open(basePort) ?? throw new Exception("bind copy 2");
    Check(LocalUdpTransport.Open(basePort) == null, "a third copy finds both ports taken");
    t2.PeerTimeoutUs = 300_000;
    using var a = new Node(t1);
    using var b = new Node(t2);
    Check(t1.Copy == 1 && t2.Copy == 2, "copies");
    Check(!a.Bridge.SyncMode, "UDP runs on the network thread");
    Check(a.Session.HostId == t1.LocalPeer && b.Session.HostId == t1.LocalPeer, "copy 1 hosts");
    // nobody connected yet: the state broadcast is what lets the other copy find us
    WaitFor(() =>
    {
        a.Session.BroadcastState(w => w.Write(1));
        b.Session.BroadcastState(w => w.Write(2));
        a.Session.Tick();
        b.Session.Tick();
        return a.Session.Connected && b.Session.Connected &&
               a.Session.Peers[b.Id].HelloReceived && b.Session.Peers[a.Id].HelloReceived;
    }, "discovery + Hello");
    Check(a.Session.LocalTestMode, "local test mode");
    Check(b.Session.PeerName(a.Id) == "窗口 1", "window name");
    const int n = 1000;
    var next = 0;
    var ok = true;
    b.Session.RegisterHandler(PacketType.StoryFlag, (_, r) => { ok &= r.ReadInt32() == next; next++; });
    for (var i = 0; i < n; i++)
    {
        var v = i;
        while (!a.Session.SendReliable(b.Id, PacketType.StoryFlag, w => w.Write(v)))
            Thread.Yield();
        if (i % 100 == 0)
            b.Session.Tick();
    }
    WaitFor(() => { b.Session.Tick(); return next == n; }, $"delivery ({next}/{n})");
    Check(ok, "in order");
    a.Transport.Shutdown();
    WaitFor(() => { b.Session.Tick(); return !b.Session.Connected; }, "timeout after silence");
    Check(b.Left.SequenceEqual(new[] { a.Id }), "PeerLeft");
}

// ---------------------------------------------------------------------- helpers

static void Pump(params Node[] nodes)
{
    for (var round = 0; round < 6; round++)
        foreach (var n in nodes)
            n.Session.Tick();
}

static void WaitFor(Func<bool> condition, string what, int timeoutMs = 10_000)
{
    var sw = Stopwatch.StartNew();
    while (!condition())
    {
        if (sw.ElapsedMilliseconds > timeoutMs)
            throw new Exception($"timed out waiting for {what}");
        Thread.Sleep(1);
    }
}

static void Check(bool condition, string what)
{
    if (!condition)
        throw new Exception(what);
}

static byte[] Bytes(Action<BinaryWriter> body)
{
    using var s = new MemoryStream();
    using (var w = new BinaryWriter(s, Encoding.UTF8, true))
        body(w);
    return s.ToArray();
}

static uint Fnv(string text)
{
    var h = 2166136261u;
    foreach (var b in Encoding.UTF8.GetBytes(text))
    {
        h ^= b;
        h *= 16777619u;
    }
    return h;
}

/// <summary>Transport + bridge + session, the way CoopRuntime composes them.</summary>
internal sealed class Node : IDisposable
{
    public readonly ITransport Transport;
    public readonly NetBridge Bridge;
    public readonly CoopSession Session;
    public readonly List<ulong> Joined = new();
    public readonly List<ulong> Left = new();
    public readonly List<(ulong, uint, bool)> Moves = new();

    public Node(LoopbackHub hub, string mod = "0.7.0", string game = "1.0.test", string levelGuid = "", bool gameThread = true)
        : this(hub.Join(gameThread), mod, game, levelGuid) { }

    public Node(ITransport transport, string mod = "0.7.0", string game = "1.0.test", string levelGuid = "")
    {
        Transport = transport;
        Bridge = new NetBridge(transport);
        Bridge.Start();
        Session = new CoopSession(Bridge, mod, game, () => levelGuid);
        Session.PeerJoined += Joined.Add;
        Session.PeerLeft += Left.Add;
        Session.PeerChangedRoom += (p, prev, story) => Moves.Add((p, prev, story));
    }

    public ulong Id => Transport.LocalPeer;

    public void Dispose()
    {
        Bridge.Dispose();
        Transport.Dispose();
        Session.Dispose();
    }
}
