using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;

namespace SilverPinesCoop.Net.Core
{
    /// <summary>
    /// Game thread &lt;-&gt; network bridge (port of Vespera's NetBridge).
    /// <list type="bullet">
    /// <item>Async mode (transport that does not need the game thread, e.g. the UDP link): a background network thread
    /// owns the transport. The game thread only touches two lock-free SPSC rings: game→net for sends, net→game for
    /// events, so socket I/O never runs inside a game frame. A full inbound ring spills into a bounded private backlog
    /// on the network thread instead of dropping reliable traffic.</item>
    /// <item>Sync mode (<see cref="ITransport.RequiresGameThread"/>, the Steam lobby: the game owns SteamAPI and its
    /// callback pump): no thread; sends go straight to the transport (so the caller still learns about a failed
    /// send) and <see cref="Drain"/> polls it on the game thread.</item>
    /// </list>
    /// Thread roles: one game thread calls <see cref="Send"/>, <see cref="Broadcast"/> and <see cref="Drain"/>;
    /// <see cref="Start"/> / <see cref="Stop"/> belong to the owner. <see cref="Metrics"/> is safe anywhere.
    /// </summary>
    public sealed class NetBridge : IDisposable
    {
        public const int MaxPayload = 512 * 1024;

        private struct Outbound
        {
            public ulong Peer;
            public byte Channel;
            public SendMode Mode;
            public bool Broadcast;
            public byte[] Payload;
            public int Length;
            public long EnqueuedUs;
        }

        private readonly ITransport _transport;
        private readonly bool _sync;
        private readonly SpscQueue<Outbound> _toNet;
        private readonly SpscQueue<NetEvent> _toGame;
        private readonly Queue<NetEvent> _backlog = new();   // network thread only
        private readonly int _backlogLimit;
        private readonly List<NetEvent> _pollScratch = new();
        private readonly AutoResetEvent _wake = new(false);
        private readonly int _idleWaitMs;
        private Thread _thread;
        private volatile bool _stopping;
        private volatile Exception _threadFault;

        public readonly BridgeMetrics Metrics = new();

        public NetBridge(ITransport transport, int outboundCapacity = 4096, int inboundCapacity = 4096,
                         int backlogLimit = 65536, int idleWaitMs = 1)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _sync = transport.RequiresGameThread;
            _toNet = new SpscQueue<Outbound>(outboundCapacity);
            _toGame = new SpscQueue<NetEvent>(inboundCapacity);
            _backlogLimit = backlogLimit;
            _idleWaitMs = Math.Max(1, idleWaitMs);
        }

        public ITransport Transport => _transport;
        public bool SyncMode => _sync;
        public bool Running => _sync || (_thread != null && !_stopping);

        /// <summary>The network thread died: its exception (the bridge then behaves as stopped).</summary>
        public Exception Fault => _threadFault;

        public void Start()
        {
            if (_sync || _thread != null)
                return;
            _stopping = false;
            _thread = new Thread(NetworkMain) { IsBackground = true, Name = "SilverPinesCoop.Net" };
            _thread.Start();
        }

        /// <summary>Joins the network thread after a last flush of queued sends. Does not shut the transport down.</summary>
        public void Stop()
        {
            if (_thread == null)
                return;
            _stopping = true;
            _wake.Set();
            if (!_thread.Join(2000))
                NetLog.Warning("Net bridge: the network thread did not stop within 2 s");
            _thread = null;
        }

        // ------------------------------------------------------------------ game thread

        public bool Send(ulong peer, int channel, ReadOnlySpan<byte> data, SendMode mode) =>
            Enqueue(peer, channel, data, mode, false);

        public bool Broadcast(int channel, ReadOnlySpan<byte> data, SendMode mode) => Enqueue(0, channel, data, mode, true);

        private bool Enqueue(ulong peer, int channel, ReadOnlySpan<byte> data, SendMode mode, bool broadcast)
        {
            if (data.Length > MaxPayload || channel < 0 || channel > 255)
            {
                Metrics.OutboundDropped++;
                return false;
            }
            if (_sync)
            {
                Metrics.OutboundEnqueued++;
                Metrics.OutboundBytes += data.Length;
                var ok = broadcast ? _transport.Broadcast(channel, data, mode) : _transport.Send(peer, channel, data, mode);
                if (ok)
                    Metrics.OutboundSent++;
                else
                    Metrics.OutboundSendFailed++;
                return ok;
            }
            if (!Running)
            {
                Metrics.OutboundDropped++;
                return false;
            }
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, data.Length));
            data.CopyTo(buffer);
            var msg = new Outbound
            {
                Peer = peer, Channel = (byte)channel, Mode = mode, Broadcast = broadcast, Payload = buffer,
                Length = data.Length, EnqueuedUs = NetClock.NowUs,
            };
            if (!_toNet.TryEnqueue(msg))
            {
                ArrayPool<byte>.Shared.Return(buffer);
                Metrics.OutboundDropped++;
                return false;
            }
            Metrics.OutboundEnqueued++;
            Metrics.OutboundBytes += data.Length;
            Metrics.NoteOutboundDepth(_toNet.Count);
            _wake.Set();
            return true;
        }

        /// <summary>Moves pending events into <paramref name="events"/> (the caller releases their payloads).</summary>
        public int Drain(List<NetEvent> events, int max = int.MaxValue)
        {
            var moved = 0;
            if (_sync)
            {
                var before = events.Count;
                _transport.Poll(events);
                moved = events.Count - before;
            }
            else
                while (moved < max && _toGame.TryDequeue(out var ev))
                {
                    events.Add(ev);
                    moved++;
                }
            if (moved > 0)
            {
                var now = NetClock.NowUs;
                for (var i = events.Count - moved; i < events.Count; i++)
                    Metrics.ReceiveToGame.Add(now - events[i].TimestampUs);
                Metrics.InboundDelivered += moved;
            }
            return moved;
        }

        // ------------------------------------------------------------------ network thread

        private void NetworkMain()
        {
            try
            {
                while (!_stopping)
                {
                    var busy = FlushOutbound(1024);
                    busy |= PollTransport();
                    if (!busy)
                        _wake.WaitOne(_idleWaitMs);
                }
                FlushOutbound(int.MaxValue);   // best-effort last flush
            }
            catch (Exception e)
            {
                _threadFault = e;
                _stopping = true;
                NetLog.Error($"Net bridge: network thread failed: {e}");
            }
        }

        private bool FlushOutbound(int budget)
        {
            var any = false;
            while (budget-- > 0 && _toNet.TryDequeue(out var msg))
            {
                any = true;
                var data = new ReadOnlySpan<byte>(msg.Payload, 0, msg.Length);
                bool ok;
                try
                {
                    ok = msg.Broadcast ? _transport.Broadcast(msg.Channel, data, msg.Mode)
                                       : _transport.Send(msg.Peer, msg.Channel, data, msg.Mode);
                }
                catch (Exception e)
                {
                    NetLog.Warning($"Net bridge: send failed: {e.Message}");
                    ok = false;
                }
                ArrayPool<byte>.Shared.Return(msg.Payload);
                if (ok)
                    Interlocked.Increment(ref Metrics.OutboundSentAtomic);
                else
                    Interlocked.Increment(ref Metrics.OutboundSendFailedAtomic);
                Metrics.EnqueueToSend.Add(NetClock.NowUs - msg.EnqueuedUs);
            }
            return any;
        }

        private bool PollTransport()
        {
            _pollScratch.Clear();
            _transport.Poll(_pollScratch);
            foreach (var ev in _pollScratch)
                _backlog.Enqueue(ev);
            var any = _pollScratch.Count > 0;
            while (_backlog.Count > 0 && _toGame.TryEnqueue(_backlog.Peek()))
                _backlog.Dequeue();
            Metrics.NoteInboundDepth(_toGame.Count + _backlog.Count);
            while (_backlog.Count > _backlogLimit)
            {
                var dropped = _backlog.Dequeue();
                dropped.Release();
                Interlocked.Increment(ref Metrics.InboundDropped);
            }
            return any || _backlog.Count > 0;
        }

        public void Dispose()
        {
            Stop();
            while (_toGame.TryDequeue(out var ev))
                ev.Release();
            while (_backlog.Count > 0)
                _backlog.Dequeue().Release();
            while (_toNet.TryDequeue(out var msg))
                ArrayPool<byte>.Shared.Return(msg.Payload);
            _wake.Dispose();
        }
    }

    /// <summary>Bridge telemetry (Vespera BridgeMetrics). Game-thread counters are plain fields; the *Atomic ones and
    /// <see cref="InboundDropped"/> are written by the network thread.</summary>
    public sealed class BridgeMetrics
    {
        public long OutboundEnqueued;
        public long OutboundDropped;
        public long OutboundBytes;
        public long OutboundSent;
        public long OutboundSendFailed;
        public long OutboundSentAtomic;
        public long OutboundSendFailedAtomic;
        public long InboundDelivered;
        public long InboundDropped;
        public int OutboundHighWater;
        public int InboundHighWater;
        public readonly LatencySampler ReceiveToGame = new();
        public readonly LatencySampler EnqueueToSend = new();

        public long Sent => OutboundSent + Interlocked.Read(ref OutboundSentAtomic);
        public long SendFailed => OutboundSendFailed + Interlocked.Read(ref OutboundSendFailedAtomic);

        internal void NoteOutboundDepth(int depth)
        {
            if (depth > OutboundHighWater)
                OutboundHighWater = depth;
        }

        internal void NoteInboundDepth(int depth)
        {
            if (depth > Volatile.Read(ref InboundHighWater))
                Volatile.Write(ref InboundHighWater, depth);
        }
    }

    /// <summary>Fixed ring of the last N latency samples (µs), one writer thread; percentiles are a best-effort snapshot.</summary>
    public sealed class LatencySampler
    {
        private readonly long[] _samples;
        private long _count;

        public LatencySampler(int capacity = 1024) => _samples = new long[Math.Max(16, capacity)];

        public long Count => Interlocked.Read(ref _count);

        public void Add(long us)
        {
            var n = _count;
            _samples[n % _samples.Length] = Math.Max(0, us);
            Interlocked.Exchange(ref _count, n + 1);
        }

        /// <summary>p in [0, 1]; 0 when there are no samples.</summary>
        public long Percentile(double p)
        {
            var n = (int)Math.Min(Count, _samples.Length);
            if (n == 0)
                return 0;
            var copy = new long[n];
            Array.Copy(_samples, copy, n);
            Array.Sort(copy);
            return copy[Math.Clamp((int)Math.Round(p * (n - 1)), 0, n - 1)];
        }
    }
}
