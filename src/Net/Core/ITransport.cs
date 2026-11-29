using System;
using System.Collections.Generic;

namespace SilverPinesCoop.Net.Core
{
    /// <summary>
    /// Unified transport (port of Vespera's ITransport): a Steam lobby, the two-copy UDP link and the in-memory
    /// loopback used by the tests all implement it.
    /// <para>Threading: one thread drives an instance at a time (the <see cref="NetBridge"/> network thread, or the
    /// game thread when <see cref="RequiresGameThread"/>). Only <see cref="Stats"/>, <see cref="LocalPeer"/> and
    /// <see cref="RequiresGameThread"/> may be read from other threads.</para>
    /// <para>Membership is the transport's job: it reports PeerConnected / PeerDisconnected and delivers packets only
    /// from connected peers (Steam: lobby members; UDP: the other copy once it has been heard).</para>
    /// </summary>
    public interface ITransport : IDisposable
    {
        /// <summary>Short id for logs and status: "steam", "udp", "loopback".</summary>
        string Kind { get; }

        /// <summary>0 until the transport knows who it is (e.g. before Steam is up).</summary>
        ulong LocalPeer { get; }

        /// <summary>The session coordinator (Steam: lobby owner; UDP: copy 1); 0 when unknown.</summary>
        ulong HostPeer { get; }

        /// <summary>Can carry traffic now (Steam: in a lobby; UDP: socket bound).</summary>
        bool Active { get; }

        /// <summary>True when the transport touches state owned by the game thread (Steam's API pump): the bridge then
        /// drives it synchronously from the game thread instead of a network thread.</summary>
        bool RequiresGameThread { get; }

        /// <summary>True when the peer is only discovered through its traffic (UDP link): the game keeps announcing
        /// itself with <see cref="Broadcast"/> even before anyone is connected.</summary>
        bool DiscoversPeersByTraffic { get; }

        TransportStats Stats { get; }

        bool Send(ulong peer, int channel, ReadOnlySpan<byte> data, SendMode mode);

        /// <summary>To every connected peer (UDP link: to the other copy's port, connected or not).</summary>
        bool Broadcast(int channel, ReadOnlySpan<byte> data, SendMode mode);

        /// <summary>Non-blocking: appends every pending event.</summary>
        void Poll(List<NetEvent> events);

        /// <summary>Display name for a peer id.</summary>
        string PeerName(ulong peer);

        /// <summary>Graceful when possible. Idempotent. Pending disconnect events may still be polled afterwards.</summary>
        void Shutdown();
    }
}
