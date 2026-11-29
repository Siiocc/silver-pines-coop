using System;
using System.Collections.Generic;
using SilverPinesCoop.Net.Core;
using SilverPinesCoop.Steam;

namespace SilverPinesCoop.Net.Transports
{
    /// <summary>
    /// Co-op over a friends-only Steam lobby and SteamNetworkingMessages (no SendP2PPacket), as an
    /// <see cref="ITransport"/>.
    /// <list type="bullet">
    /// <item>Lobby: <see cref="CreateLobby"/> creates one and opens the invite overlay; an invite accepted in the overlay
    /// (GameLobbyJoinRequested_t) or a "+connect_lobby id" launch joins one; LobbyEnter_t completes both.</item>
    /// <item>Membership: lobby members (refreshed every second and on LobbyChatUpdate_t) become PeerConnected /
    /// PeerDisconnected events. Session requests are accepted only from members; packets from anyone else are
    /// dropped.</item>
    /// </list>
    /// Steam belongs to the game (Steamworks.NET's SteamManager, app 2333000, manual callback dispatch: see
    /// <see cref="SteamCallbackPump"/>), so this transport <see cref="RequiresGameThread"/>: the bridge polls it from
    /// the game's Update.
    /// </summary>
    public sealed class SteamLobbyTransport : ITransport
    {
        public enum LobbyState { Idle, Creating, Joining, InLobby }

        private const long MemberRefreshUs = 1_000_000;
        private const long SteamProbeUs = 1_000_000;

        private readonly int _maxPlayers;
        private readonly string _gameVersion;
        private readonly ulong _autoJoinLobby;
        private readonly HashSet<ulong> _members = new();   // other members only
        private readonly HashSet<ulong> _scratch = new();
        private readonly List<ulong> _gone = new();
        private readonly List<NetEvent> _pending = new();   // membership events raised outside Poll
        private IntPtr _user, _utils, _friends, _matchmaking, _messages;
        private long _nextProbeUs;
        private long _nextMemberRefreshUs;
        private bool _refreshedThisPoll;
        private ulong _pendingLobbyCall;   // CreateLobby / JoinLobby call in flight
        private ulong _targetLobby;        // the lobby being joined (0 while creating: id not known yet)
        private bool _shutdown;

        public SteamLobbyTransport(int maxPlayers, string gameVersion, ulong autoJoinLobby)
        {
            _maxPlayers = Math.Max(2, maxPlayers);
            _gameVersion = gameVersion ?? "";
            _autoJoinLobby = autoJoinLobby;
        }

        public string Kind => TransportKinds.Steam;
        public ulong LocalPeer { get; private set; }
        public bool Ready { get; private set; }
        public string Fatal { get; private set; }
        public uint AppId { get; private set; }
        public string LocalName { get; private set; } = "";
        public LobbyState State { get; private set; } = LobbyState.Idle;
        public ulong LobbyId { get; private set; }
        public int MaxPlayers => _maxPlayers;

        /// <summary>Lobby members including us.</summary>
        public int MemberCount => State == LobbyState.InLobby ? _members.Count + 1 : 0;

        public ulong HostPeer => SteamAlive() && State == LobbyState.InLobby && LobbyId != 0
            ? SteamNative.SteamAPI_ISteamMatchmaking_GetLobbyOwner(_matchmaking, LobbyId)
            : 0;

        public bool Active => Ready && State == LobbyState.InLobby;
        public bool RequiresGameThread => true;
        public bool DiscoversPeersByTraffic => false;
        public TransportStats Stats { get; } = new();

        // ------------------------------------------------------------------ lobby control (game thread)

        public void CreateLobby()
        {
            if (!Ready || State != LobbyState.Idle)
                return;
            var call = SteamNative.SteamAPI_ISteamMatchmaking_CreateLobby(_matchmaking, SteamNative.LobbyTypeFriendsOnly, _maxPlayers);
            _pendingLobbyCall = call;
            _targetLobby = 0;
            SteamCallbackPump.ExpectCallResult(call, SteamNative.CallbackLobbyCreated);
            State = LobbyState.Creating;
            NetLog.Info("Creating lobby...");
        }

        public void JoinLobby(ulong lobby)
        {
            if (!Ready || lobby == 0 || lobby == LobbyId)
                return;
            if (State != LobbyState.Idle)
                LeaveLobby();
            var call = SteamNative.SteamAPI_ISteamMatchmaking_JoinLobby(_matchmaking, lobby);
            _pendingLobbyCall = call;
            _targetLobby = lobby;
            SteamCallbackPump.ExpectCallResult(call, SteamNative.CallbackLobbyEnter);
            State = LobbyState.Joining;
            NetLog.Info($"Joining lobby {lobby}...");
        }

        /// <summary>Leaves the lobby and closes every session; each member becomes a PeerDisconnected event.</summary>
        public void LeaveLobby()
        {
            if (LobbyId != 0 && SteamAlive())
            {
                foreach (var peer in _members)
                    CloseSession(peer);
                SteamNative.SteamAPI_ISteamMatchmaking_LeaveLobby(_matchmaking, LobbyId);
                NetLog.Info($"Left lobby {LobbyId}");
            }
            foreach (var peer in _members)
                _pending.Add(NetEvent.Disconnected(peer));
            _members.Clear();
            LobbyId = 0;
            _pendingLobbyCall = 0;
            _targetLobby = 0;
            State = LobbyState.Idle;
        }

        public void OpenInviteOverlay()
        {
            if (Ready && LobbyId != 0)
                SteamNative.SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog(_friends, LobbyId);
        }

        // ------------------------------------------------------------------ ITransport

        public void Poll(List<NetEvent> events)
        {
            _refreshedThisPoll = false;
            if (!_shutdown && Fatal == null)
            {
                var now = NetClock.NowUs;
                if (!Ready)
                    Probe(now);
                if (Ready && SteamAlive())
                {
                    PumpCallbacks();
                    if (State == LobbyState.InLobby && now >= _nextMemberRefreshUs)
                        RefreshMembers();
                    if (State == LobbyState.InLobby)
                    {
                        Receive(Packets.ChannelUnreliable);
                        Receive(Packets.ChannelReliable);
                    }
                }
            }
            if (_pending.Count == 0)
                return;
            events.AddRange(_pending);
            _pending.Clear();
        }

        public unsafe bool Send(ulong peer, int channel, ReadOnlySpan<byte> data, SendMode mode)
        {
            if (!Active || peer == 0 || peer == LocalPeer)
                return false;
            var identity = SteamNative.Identity(peer);
            int result;
            fixed (byte* p = data)
                result = SteamNative.SteamAPI_ISteamNetworkingMessages_SendMessageToUser(_messages, &identity, p, (uint)data.Length,
                                                                                        Flags(mode), channel);
            if (result == SteamNative.ResultOK)
            {
                Stats.Sent(data.Length);
                return true;
            }
            Stats.SendFailures++;
            return false;
        }

        public bool Broadcast(int channel, ReadOnlySpan<byte> data, SendMode mode)
        {
            var ok = true;
            foreach (var peer in _members)
                ok &= Send(peer, channel, data, mode);
            return ok;
        }

        public string PeerName(ulong steamId)
        {
            if (steamId == LocalPeer && !string.IsNullOrEmpty(LocalName))
                return LocalName;
            var name = Ready && SteamAlive() ? SteamNative.Utf8(SteamNative.SteamAPI_ISteamFriends_GetFriendPersonaName(_friends, steamId)) : null;
            return string.IsNullOrEmpty(name) ? steamId.ToString() : name;
        }

        /// <summary>Leave the lobby while Steam still runs (call before the game's SteamManager shuts Steam down);
        /// afterwards no Steam call is made any more.</summary>
        public void Shutdown()
        {
            if (_shutdown)
                return;
            LeaveLobby();
            _shutdown = true;
            Ready = false;
        }

        public void Dispose() => Shutdown();

        private static int Flags(SendMode mode) => mode switch
        {
            SendMode.Reliable => SteamNative.SendReliable | SteamNative.SendAutoRestartBrokenSession,
            _ => SteamNative.SendUnreliableNoNagle | SteamNative.SendAutoRestartBrokenSession,
        };

        // ------------------------------------------------------------------ Steam plumbing

        private void Probe(long now)
        {
            if (now < _nextProbeUs)
                return;
            _nextProbeUs = now + SteamProbeUs;
            if (SteamNative.LoadedModule == IntPtr.Zero || SteamNative.SteamAPI_GetHSteamUser() == 0)
                return;   // the game's SteamManager has not initialized Steam yet
            _user = SteamNative.SteamAPI_SteamUser_v021();
            _utils = SteamNative.SteamAPI_SteamUtils_v010();
            _friends = SteamNative.SteamAPI_SteamFriends_v017();
            _matchmaking = SteamNative.SteamAPI_SteamMatchmaking_v009();
            _messages = SteamNative.SteamAPI_SteamNetworkingMessages_SteamAPI_v002();
            if (_user == IntPtr.Zero || _utils == IntPtr.Zero || _friends == IntPtr.Zero || _matchmaking == IntPtr.Zero ||
                _messages == IntPtr.Zero)
                return;
            var self = SteamNative.SteamAPI_ISteamUser_GetSteamID(_user);
            if (self == 0)
                return;
            try
            {
                SteamCallbackPump.TryInstall();
            }
            catch (Exception e)
            {
                Fatal = "Steam 回调挂钩失败，联机不可用（详见 BepInEx 日志）";
                NetLog.Error($"Could not hook SteamAPI_ManualDispatch_GetNextCallback, co-op disabled: {e}");
                return;
            }
            var netUtils = SteamNative.SteamAPI_SteamNetworkingUtils_SteamAPI_v004();
            if (netUtils != IntPtr.Zero)
                SteamNative.SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(netUtils);
            LocalPeer = self;
            AppId = SteamNative.SteamAPI_ISteamUtils_GetAppID(_utils);
            LocalName = SteamNative.Utf8(SteamNative.SteamAPI_ISteamFriends_GetPersonaName(_friends)) ?? "";
            Ready = true;
            NetLog.Info($"Steam ready: app {AppId}, {LocalName} ({LocalPeer})");
            if (_autoJoinLobby != 0)
                JoinLobby(_autoJoinLobby);
        }

        private void PumpCallbacks()
        {
            while (SteamCallbackPump.TryDequeue(out var cb))
            {
                switch (cb.Id)
                {
                    case SteamNative.CallbackLobbyCreated:
                        OnLobbyCreated(cb);
                        break;
                    case SteamNative.CallbackLobbyEnter:
                        OnLobbyEnter(cb);
                        break;
                    case SteamNative.CallbackGameLobbyJoinRequested:
                        // GameLobbyJoinRequested_t: CSteamID m_steamIDLobby, CSteamID m_steamIDFriend
                        var lobby = BitConverter.ToUInt64(cb.Data, 0);
                        var friend = BitConverter.ToUInt64(cb.Data, 8);
                        NetLog.Info($"Join requested through Steam: lobby {lobby} (from {PeerName(friend)})");
                        JoinLobby(lobby);
                        break;
                    case SteamNative.CallbackLobbyChatUpdate:
                        // LobbyChatUpdate_t: lobby, user changed, user making change, state change flags
                        if (BitConverter.ToUInt64(cb.Data, 0) == LobbyId)
                            _nextMemberRefreshUs = 0;
                        break;
                    case SteamNative.CallbackSessionRequest:
                        OnSessionRequest(cb);
                        break;
                    case SteamNative.CallbackSessionFailed:
                        // SteamNetworkingMessagesSessionFailed_t: SteamNetConnectionInfo_t, m_identityRemote first
                        NetLog.Warning($"Session with {PeerName(BitConverter.ToUInt64(cb.Data, 8))} failed");
                        break;
                }
            }
        }

        private void OnLobbyCreated(SteamCallback cb)
        {
            // LobbyCreated_t: EResult m_eResult, uint64 m_ulSteamIDLobby
            var result = BitConverter.ToInt32(cb.Data, 0);
            var lobby = BitConverter.ToUInt64(cb.Data, 8);
            if (cb.ApiCall != _pendingLobbyCall)
            {
                // a CreateLobby we gave up on (left / joined another lobby meanwhile)
                if (!cb.IoFailure && result == SteamNative.ResultOK && lobby != 0 && lobby != LobbyId && SteamAlive())
                    SteamNative.SteamAPI_ISteamMatchmaking_LeaveLobby(_matchmaking, lobby);
                return;
            }
            if (cb.IoFailure || result != SteamNative.ResultOK || lobby == 0)
            {
                NetLog.Error($"CreateLobby failed (EResult {result}, io failure {cb.IoFailure})");
                State = LobbyState.Idle;
                return;
            }
            NetLog.Info($"Lobby {lobby} created");
            if (State == LobbyState.Creating)
                _targetLobby = lobby;   // LobbyEnter_t (before or after this) finishes the setup
        }

        private void OnLobbyEnter(SteamCallback cb)
        {
            // LobbyEnter_t (pack 8): uint64 lobby, uint32 chat permissions, bool locked, uint32 response @16
            var lobby = BitConverter.ToUInt64(cb.Data, 0);
            var response = BitConverter.ToUInt32(cb.Data, 16);
            if (State == LobbyState.InLobby && lobby == LobbyId)
                return;   // delivered twice: as the JoinLobby call result and as a broadcast
            if (State != LobbyState.Creating && State != LobbyState.Joining)
                return;
            if (cb.ApiCall != 0 && cb.ApiCall != _pendingLobbyCall)
                return;   // result of an older JoinLobby
            if (_targetLobby != 0 && lobby != _targetLobby)
                return;   // some other lobby (e.g. one we created and then abandoned)
            if (response != SteamNative.ChatRoomEnterSuccess)
            {
                NetLog.Error($"Entering lobby {lobby} failed (EChatRoomEnterResponse {response})");
                State = LobbyState.Idle;
                return;
            }
            var created = State == LobbyState.Creating;
            LobbyId = lobby;
            State = LobbyState.InLobby;
            _pendingLobbyCall = 0;
            _targetLobby = 0;
            if (created)
            {
                SetLobbyData("sp_coop", Packets.ProtocolVersion.ToString());
                SetLobbyData("sp_coop_game", _gameVersion);
                OpenInviteOverlay();
            }
            else
            {
                var protocol = GetLobbyData("sp_coop");
                if (protocol != Packets.ProtocolVersion.ToString())
                    NetLog.Warning($"Lobby {lobby} has co-op protocol '{protocol}', this mod speaks {Packets.ProtocolVersion}");
            }
            NetLog.Info($"In lobby {lobby} (owner {PeerName(SteamNative.SteamAPI_ISteamMatchmaking_GetLobbyOwner(_matchmaking, lobby))})");
            RefreshMembers();
        }

        private unsafe void OnSessionRequest(SteamCallback cb)
        {
            // SteamNetworkingMessagesSessionRequest_t: SteamNetworkingIdentity m_identityRemote
            var type = BitConverter.ToInt32(cb.Data, 0);
            var peer = BitConverter.ToUInt64(cb.Data, 8);
            if (type != SteamNative.IdentitySteamIdType || !IsMember(peer))   // the request can arrive before LobbyChatUpdate_t
            {
                NetLog.Warning($"Ignored a session request from {peer} (not in our lobby)");
                return;
            }
            var identity = SteamNative.Identity(peer);
            var ok = SteamNative.SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser(_messages, &identity) != 0;
            NetLog.Info($"Session with {PeerName(peer)} {(ok ? "accepted" : "could not be accepted")}");
        }

        private void RefreshMembers()
        {
            _nextMemberRefreshUs = NetClock.NowUs + MemberRefreshUs;
            var count = SteamNative.SteamAPI_ISteamMatchmaking_GetNumLobbyMembers(_matchmaking, LobbyId);
            _scratch.Clear();
            for (var i = 0; i < count; i++)
            {
                var member = SteamNative.SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex(_matchmaking, LobbyId, i);
                if (member != 0 && member != LocalPeer)
                    _scratch.Add(member);
            }
            foreach (var member in _scratch)
                if (_members.Add(member))
                    _pending.Add(NetEvent.Connected(member));
            _gone.Clear();
            foreach (var member in _members)
                if (!_scratch.Contains(member))
                    _gone.Add(member);
            foreach (var member in _gone)
            {
                _members.Remove(member);
                CloseSession(member);
                _pending.Add(NetEvent.Disconnected(member));
            }
        }

        /// <summary>A member, refreshing the member list at most once per poll for a sender we do not know yet.</summary>
        private bool IsMember(ulong peer)
        {
            if (_members.Contains(peer))
                return true;
            if (State != LobbyState.InLobby || _refreshedThisPoll)
                return false;
            _refreshedThisPoll = true;
            RefreshMembers();
            return _members.Contains(peer);
        }

        private unsafe void Receive(int channel)
        {
            const int batch = 32;
            var messages = stackalloc IntPtr[batch];
            for (var round = 0; round < 16; round++)
            {
                var n = SteamNative.SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(_messages, channel, messages, batch);
                if (n <= 0)
                    return;
                for (var i = 0; i < n; i++)
                {
                    var msg = (byte*)messages[i];
                    try
                    {
                        var peerType = *(int*)(msg + SteamNative.MsgPeerOffset);
                        var peer = *(ulong*)(msg + SteamNative.MsgPeerOffset + 8);
                        var data = *(byte**)(msg + SteamNative.MsgDataOffset);
                        var size = *(int*)(msg + SteamNative.MsgSizeOffset);
                        if (peerType != SteamNative.IdentitySteamIdType || peer == LocalPeer || !IsMember(peer) ||
                            size <= 0 || size > NetBridge.MaxPayload || data == null)
                        {
                            Stats.ReceiveDropped++;
                            continue;
                        }
                        Stats.Received(size);
                        _pending.Add(NetEvent.Packet(peer, channel, new ReadOnlySpan<byte>(data, size)));
                    }
                    finally
                    {
                        SteamNative.SteamAPI_SteamNetworkingMessage_t_Release(messages[i]);
                    }
                }
                if (n < batch)
                    return;
            }
        }

        private bool SteamAlive() => Ready && !_shutdown && SteamNative.SteamAPI_GetHSteamUser() != 0;

        private unsafe void CloseSession(ulong peer)
        {
            if (!SteamAlive())
                return;
            var identity = SteamNative.Identity(peer);
            SteamNative.SteamAPI_ISteamNetworkingMessages_CloseSessionWithUser(_messages, &identity);
        }

        private unsafe void SetLobbyData(string key, string value)
        {
            var k = System.Text.Encoding.UTF8.GetBytes(key + "\0");
            var v = System.Text.Encoding.UTF8.GetBytes((value ?? "") + "\0");
            fixed (byte* pk = k)
            fixed (byte* pv = v)
                SteamNative.SteamAPI_ISteamMatchmaking_SetLobbyData(_matchmaking, LobbyId, pk, pv);
        }

        private unsafe string GetLobbyData(string key)
        {
            var k = System.Text.Encoding.UTF8.GetBytes(key + "\0");
            fixed (byte* pk = k)
                return SteamNative.Utf8(SteamNative.SteamAPI_ISteamMatchmaking_GetLobbyData(_matchmaking, LobbyId, pk));
        }
    }
}
