using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;

namespace SilverPinesCoop.Net.Core
{
    // Port of Vespera's vespera::net basic types (include/vespera/net/types.hpp) to C#.
    // Everything under Net/Core is plain .NET: no Unity, BepInEx or Steam, so it runs in the offline harness.

    /// <summary>How a message is delivered (Vespera SendFlags).</summary>
    public enum SendMode : byte
    {
        Reliable = 0,          // retransmitted until acknowledged, ordered per channel
        Unreliable = 1,        // may be lost
        UnreliableNoDelay = 2, // may be lost, never batched / delayed (Steam: NoNagle)
    }

    public enum NetEventType : byte
    {
        PeerConnected,
        PeerDisconnected,
        Packet,
    }

    /// <summary>One transport event. A packet's <see cref="Payload"/> is rented from <see cref="ArrayPool{T}.Shared"/>
    /// and owned by whoever holds the event: <see cref="Release"/> it after use (the session does).</summary>
    public struct NetEvent
    {
        public NetEventType Type;
        public ulong Peer;
        public byte Channel;
        public byte[] Payload;
        public int Length;
        public long TimestampUs;   // NetClock time at which the transport produced it

        public static NetEvent Connected(ulong peer) =>
            new() { Type = NetEventType.PeerConnected, Peer = peer, TimestampUs = NetClock.NowUs };

        public static NetEvent Disconnected(ulong peer) =>
            new() { Type = NetEventType.PeerDisconnected, Peer = peer, TimestampUs = NetClock.NowUs };

        /// <summary>A packet event holding a pooled copy of <paramref name="data"/>.</summary>
        public static NetEvent Packet(ulong peer, int channel, ReadOnlySpan<byte> data)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, data.Length));
            data.CopyTo(buffer);
            return new NetEvent
            {
                Type = NetEventType.Packet, Peer = peer, Channel = (byte)channel, Payload = buffer, Length = data.Length,
                TimestampUs = NetClock.NowUs,
            };
        }

        public ReadOnlySpan<byte> Data => Payload == null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(Payload, 0, Length);

        public void Release()
        {
            if (Payload != null)
                ArrayPool<byte>.Shared.Return(Payload);
            Payload = null;
            Length = 0;
        }
    }

    /// <summary>Monotonic microseconds (Vespera monotonic_us), safe on any thread.</summary>
    public static class NetClock
    {
        private static readonly long Start = Stopwatch.GetTimestamp();
        public static long NowUs => (Stopwatch.GetTimestamp() - Start) * 1_000_000 / Stopwatch.Frequency;
    }

    /// <summary>Transport counters. Each counter has one writer thread (the thread driving the transport); readers on
    /// other threads see eventually consistent values.</summary>
    public sealed class TransportStats
    {
        public long PacketsSent;
        public long PacketsReceived;
        public long BytesSent;
        public long BytesReceived;
        public long SendFailures;
        public long ReceiveDropped;   // malformed, oversized or from a non-member

        public void Sent(int bytes)
        {
            Interlocked.Increment(ref PacketsSent);
            Interlocked.Add(ref BytesSent, bytes);
        }

        public void Received(int bytes)
        {
            Interlocked.Increment(ref PacketsReceived);
            Interlocked.Add(ref BytesReceived, bytes);
        }
    }

    /// <summary>Where core log lines go: the plugin points this at BepInEx, the harness at the console.</summary>
    public static class NetLog
    {
        public static Action<string> Info = _ => { };
        public static Action<string> Warning = _ => { };
        public static Action<string> Error = _ => { };
    }
}
