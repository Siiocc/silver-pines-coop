using System;
using System.Collections.Generic;
using SilverPinesCoop.Net.Core;

namespace SilverPinesCoop.Net.Transports
{
    /// <summary>
    /// In-memory transport for the offline harness (port of Vespera's LoopbackTransport / LoopbackHub): any number of
    /// endpoints on one hub, star membership around the first endpoint (the host), and optional impairment of
    /// unreliable traffic (seeded drop rate) so tests stay deterministic. Single-threaded: drive every endpoint from
    /// one thread, or give each its own async <see cref="NetBridge"/> (the hub then locks).
    /// </summary>
    public sealed class LoopbackHub
    {
        private readonly object _lock = new();
        private readonly List<LoopbackTransport> _endpoints = new();
        private readonly Random _random;
        private ulong _nextId = 100;

        public LoopbackHub(int seed = 1) => _random = new Random(seed);

        /// <summary>Probability [0, 1] that an Unreliable / UnreliableNoDelay message is dropped.</summary>
        public double UnreliableDropRate { get; set; }

        public LoopbackTransport Join(bool requiresGameThread = true)
        {
            lock (_lock)
            {
                var t = new LoopbackTransport(this, _nextId++, requiresGameThread);
                _endpoints.Add(t);
                foreach (var other in _endpoints)
                    if (other != t && other.Active)
                    {
                        other.Enqueue(NetEvent.Connected(t.LocalPeer));
                        t.Enqueue(NetEvent.Connected(other.LocalPeer));
                    }
                return t;
            }
        }

        internal ulong HostOf()
        {
            lock (_lock)
            {
                foreach (var e in _endpoints)
                    if (e.Active)
                        return e.LocalPeer;
                return 0;
            }
        }

        internal bool Deliver(LoopbackTransport from, ulong to, int channel, ReadOnlySpan<byte> data, SendMode mode)
        {
            lock (_lock)
            {
                var delivered = false;
                foreach (var e in _endpoints)
                {
                    if (e == from || !e.Active || (to != 0 && e.LocalPeer != to))
                        continue;
                    delivered = true;
                    if (mode != SendMode.Reliable && UnreliableDropRate > 0 && _random.NextDouble() < UnreliableDropRate)
                        continue;
                    e.Enqueue(NetEvent.Packet(from.LocalPeer, channel, data));
                }
                return delivered || to == 0;
            }
        }

        internal void Leave(LoopbackTransport t)
        {
            lock (_lock)
                foreach (var e in _endpoints)
                    if (e != t && e.Active)
                        e.Enqueue(NetEvent.Disconnected(t.LocalPeer));
        }
    }

    public sealed class LoopbackTransport : ITransport
    {
        private readonly LoopbackHub _hub;
        private readonly Queue<NetEvent> _inbox = new();
        private readonly object _lock = new();
        private volatile bool _active = true;

        internal LoopbackTransport(LoopbackHub hub, ulong id, bool requiresGameThread)
        {
            _hub = hub;
            LocalPeer = id;
            RequiresGameThread = requiresGameThread;
        }

        public string Kind => TransportKinds.Loopback;
        public ulong LocalPeer { get; }
        public ulong HostPeer => _hub.HostOf();
        public bool Active => _active;
        public bool RequiresGameThread { get; }
        public bool DiscoversPeersByTraffic => false;
        public TransportStats Stats { get; } = new();

        internal void Enqueue(NetEvent ev)
        {
            lock (_lock)
                _inbox.Enqueue(ev);
        }

        public bool Send(ulong peer, int channel, ReadOnlySpan<byte> data, SendMode mode)
        {
            if (!_active || peer == 0)
                return false;
            var ok = _hub.Deliver(this, peer, channel, data, mode);
            if (ok)
                Stats.Sent(data.Length);
            else
                Stats.SendFailures++;
            return ok;
        }

        public bool Broadcast(int channel, ReadOnlySpan<byte> data, SendMode mode)
        {
            if (!_active)
                return false;
            _hub.Deliver(this, 0, channel, data, mode);
            Stats.Sent(data.Length);
            return true;
        }

        public void Poll(List<NetEvent> events)
        {
            lock (_lock)
                while (_inbox.Count > 0)
                {
                    var ev = _inbox.Dequeue();
                    if (ev.Type == NetEventType.Packet)
                        Stats.Received(ev.Length);
                    events.Add(ev);
                }
        }

        public string PeerName(ulong peer) => $"loop-{peer}";

        public void Shutdown()
        {
            if (!_active)
                return;
            _active = false;
            _hub.Leave(this);
        }

        public void Dispose() => Shutdown();
    }
}
