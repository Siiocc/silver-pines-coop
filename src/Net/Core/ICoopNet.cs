using System;
using System.IO;

namespace SilverPinesCoop.Net.Core
{
    public delegate void PacketHandler(ulong sender, BinaryReader reader);

    /// <summary>
    /// What a sync module may ask of the network (the C# counterpart of Vespera's AdapterContext net part): who is
    /// here, who coordinates, where the others are, and typed reliable sends. Implemented by <see cref="CoopSession"/>;
    /// the offline harnesses implement it with stubs.
    /// </summary>
    public interface ICoopNet
    {
        ulong LocalId { get; }
        ulong HostId { get; }
        bool IsHost { get; }

        /// <summary>The single other player when exactly two are connected, else 0.</summary>
        ulong PartnerId { get; }

        /// <summary>At least one other player is connected.</summary>
        bool Connected { get; }

        /// <summary>Two copies of the game on one PC (UDP link, shared local saves).</summary>
        bool LocalTestMode { get; }

        /// <summary>The partner speaks the same protocol, mod and game version (needed for shared checkpoints).</summary>
        bool CheckpointPeerCompatible { get; }

        uint RoomHash { get; }
        string PeerName(ulong peer);
        uint PeerRoomHash(ulong peer);
        string PeerRoomName(ulong peer);
        string PeerLevelGuid(ulong peer);

        /// <summary>Reliable packet to one peer; <paramref name="body"/> writes the payload after the type byte.</summary>
        bool SendReliable(ulong peer, PacketType type, Action<BinaryWriter> body);

        /// <summary>Reliable packet to every connected peer.</summary>
        void BroadcastReliable(PacketType type, Action<BinaryWriter> body);
    }

    /// <summary>What a peer told us about itself (Hello / ChangeRoom).</summary>
    public sealed class PeerInfo
    {
        public ulong Id;
        public string Name;
        public string RoomName;
        public uint RoomHash;
        public string LevelGuid;
        public ushort ProtocolVersion;
        public string GameVersion;
        public string ModVersion;
        public bool HelloReceived;
        public long LastHeardUs;
    }
}
