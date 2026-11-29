using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using SilverPinesCoop.LocalTest;
using SilverPinesCoop.Net;
using SilverPinesCoop.Net.Core;
using SilverPinesCoop.Net.Transports;
using SilverPinesCoop.Steam;
using SilverPinesCoop.Sync;
using UnityEngine;

namespace SilverPinesCoop.Runtime
{
    /// <summary>
    /// Owns every co-op subsystem and drives them once per frame (Vespera's RuntimeContext): one transport (Steam
    /// lobby, or the two-copy UDP link with <see cref="LocalUdpTransport.LaunchFlag"/>), the <see cref="NetBridge"/>
    /// in front of it, the <see cref="CoopSession"/> message bus, the puppets and the sync modules. No singletons
    /// below it: modules get the runtime as <see cref="ICoopHost"/> and the session's handlers.
    /// <para>Plain C#, not a Unity object: <see cref="CoopHost"/> (a MonoBehaviour) forwards Update / OnGUI / quit.
    /// Teardown is ordered in <see cref="Shutdown"/>: modules first, then peers, transport, bridge thread.</para>
    /// </summary>
    public sealed class CoopRuntime : ICoopHost, IDisposable
    {
        private const ulong LoopbackPeer = 1;

        private readonly ITransport _transport;
        private readonly SteamLobbyTransport _steam;   // null in the two-copy test
        private readonly LocalUdpTransport _udp;       // null with Steam
        private readonly NetBridge _bridge;
        private readonly CoopSession _session;
        private readonly CoopOverlay _overlay;
        private readonly Dictionary<ulong, Puppet> _puppets = new();
        private readonly HashSet<ulong> _snapshotDue = new();
        private readonly List<ulong> _scratch = new();
        private readonly PlayerSnapshot _local = new();
        private readonly PlayerSnapshot _incoming = new();
        private readonly SpriteCatalog _sprites = new();
        private readonly MaterialCatalog _materials = new();
        private readonly LocalPlayer _player;
        private readonly TestWindow _window;
        private readonly WorldSync _world;
        private readonly EnemySync _enemySync;
        private readonly PauseSync _pause;
        private readonly SaveSync _save;
        private readonly CutsceneSync _cutscenes;
        private readonly FollowSync _follow;
        private readonly ProgressSync _progress;
        private readonly string _fatal;
        private float _tickAccumulator;
        private uint _sequence;
        private bool _playerPresent;
        private bool _worldSuspended;
        private bool _shutdown;
        private string _notice;
        private float _noticeUntil;
        private static string[] s_commandLine;

        public CoopRuntime()
        {
            if (HasLaunchFlag(LocalUdpTransport.LaunchFlag))
            {
                var port = Plugin.Cfg.LocalTestPort.Value;
                _udp = LocalUdpTransport.Open(port);
                if (_udp == null)
                {
                    _fatal = $"双开测试：本机端口 {port} 和 {port + 1} 都被占用";
                    Plugin.L.LogError($"Two-copy test: UDP ports {port} and {port + 1} on 127.0.0.1 are both taken");
                }
                else
                {
                    var width = Plugin.Cfg.LocalTestWindowWidth.Value;
                    if (width >= 0)
                        _window = new TestWindow(_udp.Copy, width);
                    Plugin.L.LogInfo($"Two-copy test: this is copy {_udp.Copy}, 127.0.0.1:{_udp.LocalPeer} <-> {_udp.PeerId}");
                }
            }
            if (_udp == null)
                _steam = new SteamLobbyTransport(Plugin.Cfg.MaxPlayers.Value, Application.version, CommandLineLobby());
            _transport = (ITransport)_udp ?? _steam;
            _bridge = new NetBridge(_transport);
            _bridge.Start();   // a network thread for the UDP link; Steam is polled on the game thread
            _session = new CoopSession(_bridge, Plugin.Version, Application.version, FollowSync.CurrentLevelGuid);
            _session.PeerJoined += OnPeerJoined;
            _session.PeerLeft += OnPeerLeft;
            _session.PeerChangedRoom += OnPeerChangedRoom;

            _player = new LocalPlayer(_sprites, _materials);
            _world = new WorldSync(this);
            _enemySync = new EnemySync(this);
            _pause = new PauseSync(this);
            _save = new SaveSync(this, _pause);
            _cutscenes = new CutsceneSync(this);
            _follow = new FollowSync(this);
            _progress = new ProgressSync(this, _world);
            _overlay = new CoopOverlay();
            RegisterHandlers();
            Plugin.L.LogInfo($"Co-op runtime: transport {_transport.Kind}, bridge {(_bridge.SyncMode ? "game thread" : "network thread")}");
        }

        private void RegisterHandlers()
        {
            var s = _session;
            s.RegisterHandler(PacketType.PlayerState, OnPlayerState);
            s.RegisterHandler(PacketType.MonsterDamage, OnMonsterDamage);
            s.RegisterHandler(PacketType.ProgressBegin, _progress.OnBegin);
            s.RegisterHandler(PacketType.ProgressChunk, _progress.OnChunk);
            s.RegisterHandler(PacketType.PauseState, _pause.OnState);
            // world packets are ignored while a shared checkpoint is saved / loaded
            s.RegisterHandler(PacketType.WorldEntry, Gated((p, r) => _world.OnEntry(p, r, RoomHash)));
            s.RegisterHandler(PacketType.SharedInventory, Gated((p, r) => _world.OnInventory(p, r, RoomHash)));
            s.RegisterHandler(PacketType.StoryFlag, Gated(_world.OnVariable));
            s.RegisterHandler(PacketType.CutsceneStart, Gated((p, r) => _cutscenes.OnStart(p, r, RoomHash)));
            s.RegisterHandler(PacketType.CheckpointSession, _save.OnSession);
            s.RegisterHandler(PacketType.CheckpointSaveRequest, _save.OnSaveRequest);
            s.RegisterHandler(PacketType.CheckpointSavePrepare, _save.OnSavePrepare);
            s.RegisterHandler(PacketType.CheckpointSaveAck, _save.OnSaveAck);
            s.RegisterHandler(PacketType.CheckpointSaveFinish, _save.OnSaveFinish);
            s.RegisterHandler(PacketType.CheckpointLoadRequest, _save.OnLoadRequest);
            s.RegisterHandler(PacketType.CheckpointLoadPrepare, _save.OnLoadPrepare);
            s.RegisterHandler(PacketType.CheckpointLoadAck, _save.OnLoadAck);
            s.RegisterHandler(PacketType.CheckpointLoadFinish, _save.OnLoadFinish);
            s.RegisterHandler(PacketType.CheckpointAbort, _save.OnAbort);
            s.RegisterHandler(PacketType.CheckpointDeath, _save.OnDeathRequest);
            s.RegisterHandler(PacketType.CheckpointSessionAck, _save.OnSessionAck);
            s.RegisterHandler(PacketType.CheckpointReady, _save.OnReady);
            s.RegisterHandler(PacketType.CheckpointExecute, _save.OnExecute);
        }

        private PacketHandler Gated(PacketHandler handler) => (peer, r) =>
        {
            if (!_save.SuppressWorldSync)
                handler(peer, r);
        };

        // ------------------------------------------------------------------ ICoopHost

        public ulong LocalId => _session.LocalId;
        public ulong HostId => _session.HostId;
        public bool IsHost => _session.IsHost;
        public ulong PartnerId => _session.PartnerId;
        public bool Connected => _session.Connected;
        public bool LocalTestMode => _session.LocalTestMode;
        public bool CheckpointPeerCompatible => _session.CheckpointPeerCompatible;
        public uint RoomHash => _session.RoomHash;
        public string PeerName(ulong peer) => _session.PeerName(peer);
        public uint PeerRoomHash(ulong peer) => _session.PeerRoomHash(peer);
        public string PeerRoomName(ulong peer) => _session.PeerRoomName(peer);
        public string PeerLevelGuid(ulong peer) => _session.PeerLevelGuid(peer);
        public bool SendReliable(ulong peer, PacketType type, Action<BinaryWriter> body) => _session.SendReliable(peer, type, body);
        public void BroadcastReliable(PacketType type, Action<BinaryWriter> body) => _session.BroadcastReliable(type, body);
        public bool SaveBusy => _save.Busy;

        public void ShowNotice(string text, float seconds = 4f)
        {
            _notice = text;
            _noticeUntil = Time.realtimeSinceStartup + seconds;
        }

        public bool TryGetPeerPosition(ulong peer, out Vector3 position, out uint room)
        {
            position = Vector3.zero;
            room = 0;
            return _puppets.TryGetValue(peer, out var puppet) && puppet.TryGetLatestPosition(out position, out room);
        }

        /// <summary>Keep simulating while the window is not focused: always in the two-copy test, else while connected.</summary>
        public bool KeepRunning => _udp != null || Connected;

        // ------------------------------------------------------------------ lobby (Steam only)

        public void CreateLobby() => _steam?.CreateLobby();
        public void OpenInviteOverlay() => _steam?.OpenInviteOverlay();

        public void LeaveLobby()
        {
            _save.Disconnect();
            if (_steam == null)
                return;   // the two-copy test link is not a lobby
            _steam.LeaveLobby();
            _pause.Release();
            _session.Tick();   // apply the disconnect events now: puppets and per-peer state go at once
        }

        // ------------------------------------------------------------------ frame

        public void Frame()
        {
            if (_shutdown)
                return;
            var now = Time.realtimeSinceStartup;
            if (_fatal != null || _steam?.Fatal != null)
            {
                _overlay.Status = "联机：" + (_fatal ?? _steam.Fatal);
                return;
            }
            _window?.Update(now);
            HandleKeys();
            _session.Tick();
            if (_bridge.Fault != null)
                _overlay.Status = "联机：网络线程出错（详见 BepInEx 日志）";

            _save.Update(now);
            if (_worldSuspended && !_save.SuppressWorldSync)
            {
                _world.ResetBaseline();
                _enemySync.ResetBaseline();
            }
            _worldSuspended = _save.SuppressWorldSync;
            _pause.Update(now, Connected);
            _follow.Watch(now);
            _follow.Update(now, RoomHash);
            _progress.Update(now);
            if (_progress.Loaded)
            {
                _world.ResetBaseline();   // the loaded progress is the new baseline: do not send it back
                _enemySync.ResetBaseline();
            }

            _tickAccumulator += Time.unscaledDeltaTime;
            var interval = 1f / Mathf.Clamp(Plugin.Cfg.TickRate.Value, 1, 60);
            if (_tickAccumulator >= interval)
            {
                _tickAccumulator = Math.Min(_tickAccumulator - interval, interval);
                Tick(now);
            }

            if (_puppets.Count == 0)
                return;
            var delay = Plugin.Cfg.InterpolationDelay.Value;
            var depth = PuppetDepth();
            foreach (var pair in _puppets)
            {
                var offset = pair.Key == LoopbackPeer ? new Vector3(Plugin.Cfg.LoopbackOffsetX.Value, 0f, 0f) : Vector3.zero;
                pair.Value.Render(now, delay, RoomHash, _playerPresent, offset + depth, _sprites, _materials);
            }
        }

        public void OnGui()
        {
            var message = _progress.Notice ?? _follow.Notice;
            if (string.IsNullOrEmpty(message) && _notice != null && Time.realtimeSinceStartup < _noticeUntil)
                message = _notice;
            _overlay.Draw(_pause.Notice, message, _puppets, _pause);
        }

        /// <summary>Puppets sit slightly behind the local player along the camera's view axis: at the same depth and
        /// sorting order the two players' sprites flicker in front of each other.</summary>
        private static Vector3 PuppetDepth()
        {
            var distance = Plugin.Cfg.PuppetDepthOffset.Value;
            if (distance == 0f)
                return Vector3.zero;
            var camera = Camera.main;
            var forward = camera != null ? camera.transform.forward : Vector3.forward;
            return forward * distance;
        }

        private void Tick(float now)
        {
            UpdateRoom();
            _overlay.Status = BuildStatus();
            var connected = Connected && !_save.SuppressWorldSync;
            QueueDueSnapshots();
            _world.Poll(now, connected);
            if (Plugin.Cfg.SyncEnemies.Value && !_save.SuppressWorldSync)
                _enemySync.Poll(now, RoomHash, connected);
            if (!_save.SuppressWorldSync)
                _cutscenes.Update(now, RoomHash, connected);
            var loopback = Plugin.Cfg.LoopbackTest.Value;
            // the UDP link keeps announcing itself: that is how the other copy finds us
            var sending = _transport.Active && (Connected || _transport.DiscoversPeersByTraffic);
            if (!loopback && !sending && _puppets.Count == 0)
            {
                _playerPresent = LocalPlayer.Find() != null;
                return;
            }
            _playerPresent = _player.Capture(_local, RoomHash);
            _local.Sequence = ++_sequence;

            if (loopback)
            {
                _local.ReceivedAt = now;
                Puppet(LoopbackPeer, "loopback").Push(_local);
            }
            else if (_puppets.TryGetValue(LoopbackPeer, out var loop))
            {
                loop.Destroy();
                _puppets.Remove(LoopbackPeer);
            }

            if (sending)
                _session.BroadcastState(_local.Write);
        }

        /// <summary>On join the host sends its world once the joining player is in a level (not the main menu).</summary>
        private void QueueDueSnapshots()
        {
            if (_snapshotDue.Count == 0)
                return;
            if (!Plugin.Cfg.SyncWorldOnJoin.Value || !IsHost || LocalTestMode)
            {
                _snapshotDue.Clear();
                return;
            }
            if (string.IsNullOrEmpty(FollowSync.CurrentLevelGuid()))
                return;
            _scratch.Clear();
            foreach (var peer in _snapshotDue)
                if (!string.IsNullOrEmpty(PeerLevelGuid(peer)))
                    _scratch.Add(peer);
            foreach (var peer in _scratch)
            {
                if (!_progress.Send(peer, quiet: true) && _progress.BlockedReason() != null)
                    continue;   // e.g. a cutscene or menu here: try again on a later tick
                _snapshotDue.Remove(peer);
            }
        }

        private void UpdateRoom()
        {
            var name = LocalPlayer.CurrentRoom() ?? "";
            if (name == _session.RoomName)
                return;
            var story = _follow.TakeStoryArrival(Time.realtimeSinceStartup);
            _sprites.Invalidate();
            Plugin.L.LogInfo($"Room: {name}{(story ? " (story transition)" : "")}");
            _session.SetLocalRoom(name, story);   // announced to every peer
        }

        private void HandleKeys()
        {
            var input = UnityInput.Current;
            var cfg = Plugin.Cfg;
            if (_steam != null)
            {
                if (input.GetKeyDown(cfg.CreateLobbyKey.Value))
                {
                    if (_steam.State == SteamLobbyTransport.LobbyState.Idle)
                        CreateLobby();
                    else
                        OpenInviteOverlay();
                }
                if (input.GetKeyDown(cfg.InviteKey.Value))
                    OpenInviteOverlay();
                if (input.GetKeyDown(cfg.LeaveKey.Value))
                    LeaveLobby();
            }
            if (input.GetKeyDown(cfg.LoopbackKey.Value))
            {
                var on = cfg.LoopbackTest.Value = !cfg.LoopbackTest.Value;
                Plugin.L.LogInfo($"Loopback test {(on ? "on" : "off")}");
            }
            if (input.GetKeyDown(cfg.SaveCheckpointKey.Value))
                _save.RequestSave();
            if (input.GetKeyDown(cfg.TeleportKey.Value) && Connected)
                _follow.Request(_session.FirstPeer(), Time.realtimeSinceStartup);
            if (input.GetKeyDown(cfg.PushWorldKey.Value) && Connected)
                foreach (var peer in _session.Peers.Keys)
                    _progress.Send(peer);
        }

        // ------------------------------------------------------------------ session events / packets

        private void OnPeerJoined(ulong peer)
        {
            _pause.SendTo(peer);
            _snapshotDue.Add(peer);
        }

        private void OnPeerLeft(ulong peer)
        {
            _snapshotDue.Remove(peer);
            _follow.Cancel();
            _pause.Forget(peer);
            if (_puppets.TryGetValue(peer, out var puppet))
            {
                puppet.Destroy();
                _puppets.Remove(peer);
            }
        }

        private void OnPeerChangedRoom(ulong peer, uint previous, bool story) =>
            _follow.OnPeerMoved(peer, previous, RoomHash, story, Time.realtimeSinceStartup);

        private void OnPlayerState(ulong peer, BinaryReader r)
        {
            _incoming.Read(r);
            _incoming.ReceivedAt = Time.realtimeSinceStartup;
            Puppet(peer, PeerName(peer)).Push(_incoming);
        }

        private void OnMonsterDamage(ulong peer, BinaryReader r)
        {
            var damage = MonsterDamage.Read(r);
            if (Plugin.Cfg.SyncEnemies.Value && !_save.SuppressWorldSync)
                _enemySync.OnDamage(peer, damage);
        }

        private Puppet Puppet(ulong peer, string label)
        {
            if (!_puppets.TryGetValue(peer, out var puppet))
            {
                puppet = new Puppet(peer, label);
                _puppets[peer] = puppet;
            }
            return puppet;
        }

        // ------------------------------------------------------------------ status

        private string BuildStatus()
        {
            var cfg = Plugin.Cfg;
            string text;
            if (_udp != null)
                text = $"联机（双开测试 · 窗口 {_udp.Copy}）：{(Connected ? "已连上另一个窗口" : "等待另一个窗口…")}" + PeerLines();
            else if (!_steam.Ready)
                text = "联机：等待 Steam…";
            else
                text = _steam.State switch
                {
                    SteamLobbyTransport.LobbyState.Idle => $"联机：未连接　[{cfg.CreateLobbyKey.Value}] 建房",
                    SteamLobbyTransport.LobbyState.Creating => "联机：正在创建大厅…",
                    SteamLobbyTransport.LobbyState.Joining => "联机：正在加入大厅…",
                    _ => $"联机：大厅 {_steam.MemberCount}/{_steam.MaxPlayers} 人　[{cfg.InviteKey.Value}] 邀请　[{cfg.LeaveKey.Value}] 退出" +
                         PeerLines(),
                };
            if (Connected)
            {
                var m = _bridge.Metrics;
                text += $"\n[{cfg.TeleportKey.Value}] 传送到队友　[{cfg.PushWorldKey.Value}] 把我的进度发给队友" +
                        $"\n同步：世界 发{_world.Sent}/收{_world.Applied}　敌人 发{_enemySync.Sent}/收{_enemySync.Applied}（本房间 {_enemySync.Tracked}）" +
                        $"\n网络：发 {m.Sent} / 收 {m.InboundDelivered} 包　失败 {m.SendFailed + m.OutboundDropped}　" +
                        $"收包→游戏 p50 {m.ReceiveToGame.Percentile(0.5) / 1000.0:0.0} ms";
            }
            if (!string.IsNullOrEmpty(_save.Status))
                text += "\n" + _save.Status;
            if (cfg.LoopbackTest.Value)
                text += $"\n本地镜像测试：开（[{cfg.LoopbackKey.Value}] 关闭）　房间 {Packets.ShortRoom(_session.RoomName)}";
            return text;
        }

        private string PeerLines()
        {
            var text = "";
            foreach (var pair in _session.Peers)
            {
                var same = _puppets.TryGetValue(pair.Key, out var p) && p.HasSnapshot && p.RoomHash == RoomHash;
                text += $"\n{PeerName(pair.Key)}：{(same ? "同一房间" : "在 " + Packets.ShortRoom(pair.Value.RoomName))}";
            }
            return text;
        }

        // ------------------------------------------------------------------ teardown

        /// <summary>Quiescent teardown, in dependency order: stop module traffic, leave (Steam must still be up: call
        /// from OnApplicationQuit, before the game's SteamManager shuts Steam down), forget peers and puppets, close
        /// the transport, join the network thread. Idempotent.</summary>
        public void Shutdown()
        {
            if (_shutdown)
                return;
            _shutdown = true;
            try
            {
                _save.Disconnect();
                _pause.Release();
                _transport.Shutdown();
                _session.Tick();    // disconnect events from the transport
                _session.Reset();   // whatever is left
                foreach (var puppet in _puppets.Values)
                    puppet.Destroy();
                _puppets.Clear();
            }
            finally
            {
                _bridge.Dispose();
            }
        }

        public void Dispose()
        {
            Shutdown();
            _save.Dispose();
            _session.Dispose();
            _transport.Dispose();
        }

        // ------------------------------------------------------------------ command line

        /// <summary>"+connect_lobby &lt;id&gt;" on the command line: Steam starts the game that way when an invite is
        /// accepted while it is not running.</summary>
        private static ulong CommandLineLobby()
        {
            var parts = CommandLineArgs();
            for (var i = 0; i + 1 < parts.Length; i++)
                if (parts[i] == "+connect_lobby" && ulong.TryParse(parts[i + 1].Trim('"'), out var lobby))
                    return lobby;
            return 0;
        }

        private static string[] CommandLineArgs() =>
            s_commandLine ??= (Marshal.PtrToStringUni(SteamNative.GetCommandLineW()) ?? "")
                .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

        private static bool HasLaunchFlag(string flag) => Array.IndexOf(CommandLineArgs(), flag) >= 0;
    }
}
