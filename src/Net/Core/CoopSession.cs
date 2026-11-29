using System;
using System.Collections.Generic;
using System.IO;

namespace SilverPinesCoop.Net.Core
{
    /// <summary>
    /// The co-op message bus on top of a <see cref="NetBridge"/> (the role of Vespera's StateSyncBus): peer table,
    /// Hello / ChangeRoom handshake, typed packet dispatch and per-type counters. Game-thread only.
    /// <para>Wire format is unchanged from 0.7.0 (protocol <see cref="Packets.ProtocolVersion"/>): every message is
    /// the <see cref="PacketType"/> byte then its payload; channel 0 carries only PlayerState (unreliable), every
    /// other type is reliable on channel 1.</para>
    /// <para>Unlike Vespera's bus there is no scene barrier: in Silver Pines each player walks between rooms on their
    /// own, and the story-transition follow (FollowSync) is opt-in per player, so rooms are only announced.</para>
    /// </summary>
    public sealed class CoopSession : ICoopNet, IDisposable
    {
        private readonly NetBridge _bridge;
        private readonly string _modVersion;
        private readonly string _gameVersion;
        private readonly Func<string> _levelGuid;
        private readonly Dictionary<PacketType, PacketHandler> _handlers = new();
        private readonly Dictionary<ulong, PeerInfo> _peers = new();
        private readonly List<NetEvent> _events = new();
        private readonly List<ulong> _scratch = new();
        private readonly PacketWriter _tx = new();
        private readonly byte[] _rx = new byte[NetBridge.MaxPayload];
        private readonly MemoryStream _rxStream;
        private readonly BinaryReader _rxReader;
        private string _roomName = "";
        private uint _roomHash;
        private bool _roomStory;

        public readonly SessionMetrics Metrics = new();

        /// <summary>A peer connected (its Hello has been sent; its own Hello may still be on the way).</summary>
        public event Action<ulong> PeerJoined;

        /// <summary>A peer disconnected or the session was reset.</summary>
        public event Action<ulong> PeerLeft;

        /// <summary>(peer, its previous room hash, story transition): the peer reported another room.</summary>
        public event Action<ulong, uint, bool> PeerChangedRoom;

        public CoopSession(NetBridge bridge, string modVersion, string gameVersion, Func<string> levelGuid = null)
        {
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _modVersion = modVersion ?? "";
            _gameVersion = gameVersion ?? "";
            _levelGuid = levelGuid ?? (() => "");
            _rxStream = new MemoryStream(_rx, 0, _rx.Length, true, true);   // fixed capacity, never reallocates
            _rxReader = new BinaryReader(_rxStream);
            _handlers[PacketType.Hello] = OnHello;
            _handlers[PacketType.ChangeRoom] = OnChangeRoom;
        }

        public NetBridge Bridge => _bridge;
        public ITransport Transport => _bridge.Transport;
        public IReadOnlyDictionary<ulong, PeerInfo> Peers => _peers;
        public string RoomName => _roomName;

        // ------------------------------------------------------------------ ICoopNet

        public ulong LocalId => Transport.LocalPeer;
        public ulong HostId => Transport.HostPeer;
        public bool IsHost => LocalId != 0 && HostId == LocalId;
        public bool Connected => _peers.Count > 0;
        public bool LocalTestMode => Transport.Kind == TransportKinds.LocalUdp;
        public uint RoomHash => _roomHash;

        public ulong PartnerId
        {
            get
            {
                if (_peers.Count != 1)
                    return 0;
                foreach (var id in _peers.Keys)
                    return id;
                return 0;
            }
        }

        public bool CheckpointPeerCompatible
        {
            get
            {
                var peer = PartnerId;
                return peer != 0 && _peers.TryGetValue(peer, out var info) && info.HelloReceived &&
                       info.ProtocolVersion == Packets.ProtocolVersion && info.GameVersion == _gameVersion &&
                       info.ModVersion == _modVersion;
            }
        }

        public string PeerName(ulong peer)
        {
            if (_peers.TryGetValue(peer, out var info) && !string.IsNullOrEmpty(info.Name))
                return info.Name;
            return Transport.PeerName(peer);
        }

        public uint PeerRoomHash(ulong peer) => _peers.TryGetValue(peer, out var info) ? info.RoomHash : 0;
        public string PeerRoomName(ulong peer) => _peers.TryGetValue(peer, out var info) ? info.RoomName : null;
        public string PeerLevelGuid(ulong peer) => _peers.TryGetValue(peer, out var info) ? info.LevelGuid : null;

        /// <summary>The first connected peer (co-op is two players by default), 0 when alone.</summary>
        public ulong FirstPeer()
        {
            foreach (var id in _peers.Keys)
                return id;
            return 0;
        }

        // ------------------------------------------------------------------ sending

        /// <summary>One handler per type; registering again replaces it. Hello and ChangeRoom are the session's own.</summary>
        public void RegisterHandler(PacketType type, PacketHandler handler)
        {
            if (type is PacketType.Hello or PacketType.ChangeRoom)
                throw new ArgumentException($"{type} is handled by the session itself");
            if (handler == null)
                _handlers.Remove(type);
            else
                _handlers[type] = handler;
        }

        public bool SendReliable(ulong peer, PacketType type, Action<BinaryWriter> body)
        {
            if (peer == 0)
                return false;
            Write(type, body);
            return Count(type, _bridge.Send(peer, Packets.ChannelOf(type), _tx.Span, Packets.ModeOf(type)));
        }

        public void BroadcastReliable(PacketType type, Action<BinaryWriter> body)
        {
            if (!Connected && !Transport.DiscoversPeersByTraffic)
                return;
            Write(type, body);
            Count(type, _bridge.Broadcast(Packets.ChannelOf(type), _tx.Span, Packets.ModeOf(type)));
        }

        /// <summary>Channel 0 player state to everyone (on the UDP link also how the other copy finds us).</summary>
        public void BroadcastState(Action<BinaryWriter> body)
        {
            Write(PacketType.PlayerState, body);
            Count(PacketType.PlayerState,
                  _bridge.Broadcast(Packets.ChannelUnreliable, _tx.Span, Packets.ModeOf(PacketType.PlayerState)));
        }

        /// <summary>The local player's room; a change is announced to every peer.</summary>
        public void SetLocalRoom(string name, bool story)
        {
            name ??= "";
            if (name == _roomName)
                return;
            _roomName = name;
            _roomHash = Packets.Hash(name);
            _roomStory = story;
            BroadcastReliable(PacketType.ChangeRoom, WriteRoom);
        }

        private void Write(PacketType type, Action<BinaryWriter> body)
        {
            var w = _tx.Begin(type);
            body?.Invoke(w);
            w.Flush();
        }

        private bool Count(PacketType type, bool ok)
        {
            var c = Metrics.Of(type);
            if (ok)
            {
                c.Sent++;
                c.BytesSent += _tx.Length;
            }
            else
                Metrics.SendFailed++;
            return ok;
        }

        private void WriteRoom(BinaryWriter w)
        {
            w.Write(_roomHash);
            w.Write(_roomName);
            w.Write(_levelGuid() ?? "");
            w.Write((byte)(_roomStory ? 1 : 0));
        }

        private void WriteHello(BinaryWriter w)
        {
            w.Write(Packets.ProtocolVersion);
            w.Write(_modVersion);
            w.Write(_gameVersion);
            w.Write(_roomHash);
            w.Write(_roomName);
            w.Write(_levelGuid() ?? "");
        }

        // ------------------------------------------------------------------ receiving

        /// <summary>Once per frame on the game thread: drain the bridge, track peers, dispatch packets.</summary>
        public void Tick()
        {
            _events.Clear();
            _bridge.Drain(_events);
            for (var i = 0; i < _events.Count; i++)
            {
                var ev = _events[i];
                try
                {
                    Handle(ev);
                }
                finally
                {
                    ev.Release();
                }
            }
            _events.Clear();
        }

        private void Handle(NetEvent ev)
        {
            switch (ev.Type)
            {
                case NetEventType.PeerConnected:
                    AddPeer(ev.Peer);
                    break;
                case NetEventType.PeerDisconnected:
                    RemovePeer(ev.Peer);
                    break;
                case NetEventType.Packet:
                    if (ev.Peer == 0 || ev.Peer == LocalId)
                        return;
                    if (!_peers.ContainsKey(ev.Peer))
                        AddPeer(ev.Peer);   // traffic before the connect event: the transport vouched for it
                    _peers[ev.Peer].LastHeardUs = ev.TimestampUs;
                    Dispatch(ev);
                    break;
            }
        }

        private void Dispatch(NetEvent ev)
        {
            if (ev.Length <= 0 || ev.Length > _rx.Length)
            {
                Metrics.MalformedDropped++;
                return;
            }
            _rxStream.SetLength(ev.Length);   // first: growing the length zero-fills the new range
            Buffer.BlockCopy(ev.Payload, 0, _rx, 0, ev.Length);
            _rxStream.Position = 0;
            var type = (PacketType)_rx[0];
            _rxStream.Position = 1;
            if (Packets.ChannelOf(type) != ev.Channel)
            {
                Metrics.WrongChannelDropped++;
                return;
            }
            if (!_handlers.TryGetValue(type, out var handler))
            {
                Metrics.UnhandledDropped++;
                NetLog.Warning($"No handler for packet {type} from {PeerName(ev.Peer)}");
                return;
            }
            var c = Metrics.Of(type);
            c.Received++;
            c.BytesReceived += ev.Length;
            try
            {
                handler(ev.Peer, _rxReader);
            }
            catch (EndOfStreamException)
            {
                Metrics.MalformedDropped++;
                NetLog.Warning($"Truncated {type} packet from {PeerName(ev.Peer)}");
            }
            catch (Exception e)
            {
                Metrics.HandlerErrors++;
                NetLog.Warning($"Bad {type} packet from {PeerName(ev.Peer)} on channel {ev.Channel}: {e.Message}");
            }
        }

        private void AddPeer(ulong peer)
        {
            if (peer == 0 || peer == LocalId || _peers.ContainsKey(peer))
                return;
            _peers[peer] = new PeerInfo { Id = peer, Name = Transport.PeerName(peer), LastHeardUs = NetClock.NowUs };
            Metrics.PeersJoined++;
            NetLog.Info($"{_peers[peer].Name} joined");
            SendReliable(peer, PacketType.Hello, WriteHello);   // with Steam this also opens our side of the session
            PeerJoined?.Invoke(peer);
        }

        private void RemovePeer(ulong peer)
        {
            if (!_peers.TryGetValue(peer, out var info))
                return;
            _peers.Remove(peer);
            Metrics.PeersLeft++;
            NetLog.Info($"{info.Name} left");
            PeerLeft?.Invoke(peer);
        }

        /// <summary>Forget every peer (left the lobby, quitting): PeerLeft for each.</summary>
        public void Reset()
        {
            _scratch.Clear();
            _scratch.AddRange(_peers.Keys);
            foreach (var peer in _scratch)
                RemovePeer(peer);
        }

        /// <summary>Fields appended in later protocol versions: absent when an older version sent the packet.</summary>
        public static bool More(BinaryReader r) => r.BaseStream.Position < r.BaseStream.Length;

        private void OnHello(ulong peer, BinaryReader r)
        {
            var protocol = r.ReadUInt16();
            var mod = r.ReadString();
            var game = r.ReadString();
            var roomHash = r.ReadUInt32();
            var roomName = r.ReadString();
            var levelGuid = More(r) ? r.ReadString() : "";
            NetLog.Info($"Hello from {PeerName(peer)}: protocol {protocol}, mod {mod}, game {game}, room {roomName}");
            if (protocol != Packets.ProtocolVersion || game != _gameVersion)
                NetLog.Warning($"{PeerName(peer)} runs protocol {protocol} / game {game}; this side: " +
                               $"{Packets.ProtocolVersion} / {_gameVersion}");
            if (!_peers.TryGetValue(peer, out var info))
                return;
            info.RoomName = roomName;
            info.RoomHash = roomHash;
            info.LevelGuid = levelGuid;
            info.ProtocolVersion = protocol;
            info.GameVersion = game;
            info.ModVersion = mod;
            info.HelloReceived = true;
        }

        private void OnChangeRoom(ulong peer, BinaryReader r)
        {
            var hash = r.ReadUInt32();
            var name = r.ReadString();
            var levelGuid = More(r) ? r.ReadString() : "";
            var story = More(r) && r.ReadByte() != 0;
            if (!_peers.TryGetValue(peer, out var info))
                return;
            var previous = info.RoomHash;
            info.RoomHash = hash;
            info.RoomName = name;
            info.LevelGuid = levelGuid;
            NetLog.Info($"{PeerName(peer)} -> room {name}{(story ? " (story transition)" : "")}");
            PeerChangedRoom?.Invoke(peer, previous, story);
        }

        public void Dispose()
        {
            _rxReader.Dispose();
        }
    }

    public static class TransportKinds
    {
        public const string Steam = "steam";
        public const string LocalUdp = "udp";
        public const string Loopback = "loopback";
    }

    /// <summary>Per-packet-type traffic and drop counters (Vespera SyncBusMetrics).</summary>
    public sealed class SessionMetrics
    {
        public sealed class Counter
        {
            public long Sent, Received, BytesSent, BytesReceived;
        }

        private readonly Counter[] _byType = new Counter[256];
        public long SendFailed;
        public long MalformedDropped;
        public long WrongChannelDropped;
        public long UnhandledDropped;
        public long HandlerErrors;
        public long PeersJoined;
        public long PeersLeft;

        public Counter Of(PacketType type) => _byType[(byte)type] ??= new Counter();

        public long TotalSent()
        {
            long n = 0;
            foreach (var c in _byType)
                if (c != null)
                    n += c.Sent;
            return n;
        }

        public long TotalReceived()
        {
            long n = 0;
            foreach (var c in _byType)
                if (c != null)
                    n += c.Received;
            return n;
        }
    }
}
