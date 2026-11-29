using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using SilverPinesCoop.Net.Core;

namespace SilverPinesCoop.Net.Transports
{
    /// <summary>
    /// Two copies of the game on one PC linked over 127.0.0.1 UDP instead of a Steam lobby (launch option
    /// <see cref="LaunchFlag"/>, started by coop_local_test.bat): the first copy binds BasePort, the second
    /// BasePort + 1, and each sends to the other. A datagram is the channel byte followed by the packet; loopback UDP
    /// does not drop, so channel 1 needs no retransmission here.
    /// <para>Plain sockets, no game state: runs on the <see cref="NetBridge"/> network thread. The other copy counts as
    /// connected from its first datagram and as gone after <see cref="PeerTimeoutUs"/> of silence.</para>
    /// </summary>
    public sealed class LocalUdpTransport : ITransport
    {
        public const string LaunchFlag = "--coop-local";
        private const int SioUdpConnReset = -1744830452;   // SIO_UDP_CONNRESET: no WSAECONNRESET after sending to a closed port

        private readonly Socket _socket;
        private readonly EndPoint _peer;
        private readonly byte[] _receiveBuffer = new byte[Packets.MaxMessageSize + 1];
        private readonly byte[] _sendBuffer = new byte[Packets.MaxMessageSize + 1];
        private EndPoint _from = new IPEndPoint(IPAddress.Loopback, 0);
        private bool _peerConnected;
        private long _peerLastHeardUs;
        private bool _shutdown;

        /// <summary>This copy's id is its UDP port; <see cref="Copy"/> is 1 or 2.</summary>
        public ulong PeerId { get; }
        public int Copy { get; }

        public string Kind => TransportKinds.LocalUdp;
        public ulong LocalPeer { get; }
        public ulong HostPeer => Copy == 1 ? LocalPeer : PeerId;
        public bool Active => !_shutdown;
        public bool RequiresGameThread => false;
        public bool DiscoversPeersByTraffic => true;
        public TransportStats Stats { get; } = new();

        /// <summary>Silence after which the other copy counts as gone.</summary>
        public long PeerTimeoutUs { get; set; } = 5_000_000;

        private LocalUdpTransport(Socket socket, int localPort, int peerPort, int copy)
        {
            _socket = socket;
            _peer = new IPEndPoint(IPAddress.Loopback, peerPort);
            LocalPeer = (ulong)localPort;
            PeerId = (ulong)peerPort;
            Copy = copy;
        }

        /// <summary>Binds BasePort, or BasePort + 1 when the other copy already has it; null when both are taken.</summary>
        public static LocalUdpTransport Open(int basePort)
        {
            for (var copy = 1; copy <= 2; copy++)
            {
                var port = basePort + copy - 1;
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    socket.ExclusiveAddressUse = true;
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                    socket.Blocking = false;
                    try
                    {
                        socket.IOControl(SioUdpConnReset, new byte[4], null);
                    }
                    catch (Exception)
                    {
                        // not Windows: no such reset behaviour to switch off
                    }
                    return new LocalUdpTransport(socket, port, copy == 1 ? basePort + 1 : basePort, copy);
                }
                catch (SocketException)
                {
                    socket.Dispose();
                }
            }
            return null;
        }

        public string PeerName(ulong peer) =>
            peer == LocalPeer ? $"窗口 {Copy}" : peer == PeerId ? $"窗口 {3 - Copy}" : peer.ToString();

        public bool Send(ulong peer, int channel, ReadOnlySpan<byte> data, SendMode mode) => SendToPeer(channel, data);

        public bool Broadcast(int channel, ReadOnlySpan<byte> data, SendMode mode) => SendToPeer(channel, data);

        private bool SendToPeer(int channel, ReadOnlySpan<byte> data)
        {
            if (_shutdown || data.Length > Packets.MaxMessageSize)
            {
                Stats.SendFailures++;
                return false;
            }
            _sendBuffer[0] = (byte)channel;
            data.CopyTo(new Span<byte>(_sendBuffer, 1, data.Length));
            try
            {
                var ok = _socket.SendTo(_sendBuffer, 0, data.Length + 1, SocketFlags.None, _peer) == data.Length + 1;
                if (ok)
                    Stats.Sent(data.Length);
                else
                    Stats.SendFailures++;
                return ok;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                Stats.SendFailures++;
                return false;   // the other copy is not running (yet)
            }
        }

        public void Poll(List<NetEvent> events)
        {
            if (_shutdown)
                return;
            for (var budget = 256; budget > 0; budget--)
            {
                int n;
                try
                {
                    if (_socket.Available <= 0)
                        break;
                    n = _socket.ReceiveFrom(_receiveBuffer, 0, _receiveBuffer.Length, SocketFlags.None, ref _from);
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.WouldBlock or SocketError.ConnectionReset
                                                    or SocketError.MessageSize)
                {
                    if (e.SocketErrorCode == SocketError.WouldBlock)
                        break;
                    Stats.ReceiveDropped++;
                    continue;   // a stale ICMP reset or an oversized datagram: skip it
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                if (n < 2 || _from is not IPEndPoint ep || (ulong)ep.Port != PeerId)
                {
                    Stats.ReceiveDropped++;
                    continue;   // empty, or not from the other copy
                }
                _peerLastHeardUs = NetClock.NowUs;
                if (!_peerConnected)
                {
                    _peerConnected = true;
                    events.Add(NetEvent.Connected(PeerId));
                }
                Stats.Received(n - 1);
                events.Add(NetEvent.Packet(PeerId, _receiveBuffer[0], new ReadOnlySpan<byte>(_receiveBuffer, 1, n - 1)));
            }
            if (_peerConnected && NetClock.NowUs - _peerLastHeardUs > PeerTimeoutUs)
            {
                _peerConnected = false;
                events.Add(NetEvent.Disconnected(PeerId));
            }
        }

        public void Shutdown()
        {
            if (_shutdown)
                return;
            _shutdown = true;
            _socket.Dispose();
        }

        public void Dispose() => Shutdown();
    }
}
