# Silver Pines Coop（银松镇联机 Mod）

BepInEx 6（IL2CPP，be.790）插件。走 Steam 大厅 + SteamNetworkingMessages，在同一个房间里能看到另一位玩家（2P 傀儡）。
目标版本：Windows x64，Steam 构建 **26489514**（2026-11-08 更新；也适用于旧构建 25964535），Unity 6000.3.15f1，metadata v39。双方都需要拥有游戏，并使用相同的游戏版本和 Mod 版本。

当前版本 **0.7.1**（与 0.7.0 同为协议 6，底层按 Vespera 分层完成网络/运行时解耦重构，线缆格式字节级兼容）。共同存档、死亡共同回档和共享储物箱尚未经过真实双人 Steam 联机验证，建议先用测试 profile，并保留独立存档备份。现有功能包括大厅、P2P 传输、玩家外观与位置同步、一个人双开测试，以及：
- 暂停状态：暂停菜单和过场不会冻结队友；队友傀儡上方显示「正在暂停」或「正在看过场」；
- 过场同步：在同一个房间时，一人触发过场，其他人一起播放同一段动画；
- 世界同步：通过游戏自己的存档数据同步门、可交互物、剧情触发、谜题等已观测到的状态变化；不在同一房间时也会记下，进入房间时生效，覆盖范围见「已知限制」；
- 道具各捡各的（0.6.0，0.7.0 修复）：拾取物、容器、钱和收集品按人计，一人捡走后另一人仍能捡到自己的那份（可在配置里改回共享）；
- 跟随剧情传送（0.6.0）：剧情把队友单独带到别的场景时自动跟过去，F10 随时传送到队友身边；
- 进度同步（0.7.0）：加入时房主自动发送整份进度，F11 手动发送，相当于互发存档但保留各自背包、位置和自己捡的东西；
- 剧情变量同步（存档里的 是/否 变量）；
- 怪物：同房间内的伤害和死亡同步（一边打死，两边都死）；
- 共享储物箱：Steam 双人联机时，由房主协调箱内物品、数量和库存位置；个人背包仍各自独立；
- 共同存档与回档：Steam 双人联机时，由房主协调双方保存各自的本地进度；任意一人死亡后，双方一起加载最近共同确认的存档。


## 下载与安装

从 [Releases](https://github.com/Riyel-Sinix/silver-pines-coop/releases) 下载：

- `SilverPinesCoop-0.7.1-BepInEx-be790.zip`：完整 Windows 安装包，含 BepInEx be.790、.NET 运行时、Unity 基础库及插件。
- `SilverPinesCoop-0.7.1-plugin-only.zip`：仅插件和双开工具，供已经安装相同版本 BepInEx 的用户使用。

双方退出游戏，将安装包内容解压到含 `Carpenter.exe` 的游戏根目录，然后从 Steam 启动游戏。首次启动时 BepInEx 会生成 interop 文件，需要等待几分钟；普通玩家无需安装 .NET SDK。

默认按两人联机使用。加入前从相同进度的存档开始，并保留存档备份；目前加入大厅不会完整同步房主已经发生的世界变化。本地双开启动器会自动备份存档，普通 Steam 联机请自行保留副本。

卸载本插件时，退出游戏并移除 `BepInEx/plugins/SilverPinesCoop/`；可同时删除 `BepInEx/config/com.riyelsinix.silverpines.coop.cfg`。若同时装有其他 BepInEx 插件，请保留共享的 BepInEx 和运行时文件。

## 用法

| 按键 | 作用 |
|---|---|
| F5 | 建房（好友可见的大厅），并打开 Steam 邀请窗口；已在房间里时再打开邀请窗口 |
| F7 | 打开邀请窗口 |
| F6 | 退出房间 |
| F8 | 开/关本地镜像测试：在自己旁边复制一个自己，单人就能检查傀儡的显示 |
| F9 | 请求双方共同存档：由房主调用游戏自己的轮换选槽逻辑，再协调双方保存到同一槽位索引 |
| F10 | 传送到队友：不同场景时走游戏自己的切换场景流程，到达后站到队友的位置 |
| F11 | 把自己的整份进度发给队友（游戏存档格式，对方自动载入，保留对方的个人数据） |

好友接受邀请（游戏开着时收到 `GameLobbyJoinRequested_t`，没开时 Steam 带 `+connect_lobby <id>` 启动游戏）就会自动进房间。

### 道具、剧情传送与进度同步（0.6.0 / 0.7.0）

- **道具各捡各的。** 拾取物（`ItemPickup`）、容器（`InteractableLootContainerCommand`、`ShootableLootContainer`）、钱（`InteractablePickupMoneyCommand`）和收集品（`LorePickup`）的状态不再同步：一人捡走后，另一人那边仍在，可以捡自己的。一个道具在存档里往往有好几条记录（如 `Item_Key_PlayerCar`：`Interactable`，命令为 `InteractablePickupItemCommand` + `InteractableDisableSelfCommand`，外加 `ItemPickup`），0.6.0 只停了 `ItemPickup` 那条，`Interactable` 的“已互动 / 已禁用”仍被同步，于是另一人那边道具还在却捡不了。0.7.0 按物体（存档 key `[前缀:]GUID:组件类型` 里的 GUID）整体判定：同一 GUID 下有拾取类记录，或已加载物体带拾取组件 / 拾取类交互命令（`InteractablePickup*`、`*LootContainer*`），该物体的所有记录都按人计。剧情变量 id 含 `Taken/PickedUp/Pickup/Collected/Looted` 的（通常表示某道具已被拿走）也按人计。配置 `[World] SharedPickups = true` 恢复共享，`PerPlayerFlagWords` 调整关键词。门、谜题、开关、剧情进度仍然共享。
- **跟随剧情传送。** 剧情脚本切换场景时，游戏发出的切换事件不带门或出口组件（`Actions.RaiseLevelTransitionEventChannel`），插件据此在 `ChangeRoom` 里标记“剧情传送”。原来同房间的队友会看到提示，`FollowDelay`（默认 3 秒）后自动跟过去；在过场、菜单、切换场景或共同存读档中会等可以行动再走。`[World] FollowStoryTransitions = false` 关闭。
- **F10 传送到队友。** 同一场景直接移到队友位置；不同场景时按队友报告的关卡资源 GUID 加载 `LevelMetadata`，发出和剧情脚本相同的切换场景事件，由游戏自己加载场景，到达后再移到队友最近一次同步的位置。
- **进度同步（0.7.0 重写）。** 游戏的存档槽就是 `JsonUtility.ToJson(PersistentDataStore.GetPopulatedPersistentData())`（`SaveSlotSegment.Serialise`），读档是 `PopulateFromLoadedPersistentData` + `SaveDataManager.ReloadState`（`OnLoadGameCallback`）。发送方用同样方式取出整份进度，gzip 压缩、SHA-256 校验后分块（`ProgressBegin` / `ProgressChunk`）发出；接收方在可以行动时合并并走游戏自己的读档流程重载当前场景。合并时保留接收方自己的：所在关卡与位置、主背包、储物箱、收藏/日志、地图标记、状态效果、统计、难度、自己角色的条目，以及所有按人计的拾取物条目和按人计的剧情变量。0.6.0 的逐条快照只覆盖已加载过的变量和条目，未在对方进程注册的剧情变量会被丢弃，这是 F11 看起来不生效的原因。双方都进入存档后房主自动发送一次，之后任一方按 F11 再发送。不写盘。`[World] SyncWorldOnJoin = false` 关闭加入时的自动发送。
- **首次写入的状态。** 有些物体只有被使用时才创建自己的存档数据；0.6.0 把“从无到有”一律当作基线，不会发送。0.7.0 在条目出现超过 2 秒、且距最近一次进入或载入场景超过 3 秒后，把首次写入当作玩家操作同步出去。

### 共享储物箱（0.5.0）

Steam 双人联机后，储物库存由房主作为协调方，连接时会把房主储物箱内容发给队友；之后任一方整理储物箱，变更会同步给另一方。物品定义、库存位置、数量和可序列化数值状态会一并传输。请避免两人同时打开并整理储物箱，以免同时修改时后到的整份库存覆盖先前改动。个人背包、地图和血量仍各自独立。本地双开测试共用一份存档，不能验证此功能。

### 共同存档与死亡回档（0.4.0）

首次联机时，两人先进入相同进度的本地存档。加入大厅后，任意一人按 F9 即可请求共同存档；原版存档流程选定槽位时，也会被插件接管为双方共同保存。操作期间双方暂停，自动交换就绪确认后，各自在自己的本地 profile 中保存到相同槽位索引。只有双方都收到游戏的写盘成功事件，才把它记为最近共同存档（checkpoint）。请等待状态栏显示双方完成，再继续游戏。

存在共同存档时，任意一人死亡会自动请求双方一起回到该共同存档；联机期间从原版菜单手动加载任何槽位，也会改为加载最近共同存档。首次共同存档前，死亡菜单仍可按原版读取本地进度；两人恢复到相同进度并共同保存后，才启用双方回档。操作中的重复存读档请求不会再次写盘。

插件只发送存读档指令和确认，**不传输存档文件**。两人始终使用各自的本地 profile；共同存档不会补齐加入前的世界差异，也不保证两份历史进度完全一致。个人背包、地图与血量仍各自保存。请用相同进度开始，并优先在测试 profile 上验证。

断线后重新联机时，插件会检查持久化的共同存档标识、搭档 SteamID 和槽位是否一致，以及各自当前 profile 是否仍对应原来的本地存档且槽位存在；全部匹配才能恢复共同存档关系。不匹配时需重新共同保存。不要手动修改配置里的 `LastCheckpoint*` 记录来绕过检查。

保存或加载失败、超时、断线都会显示提示。尚未执行时取消操作；一旦已开始写盘或加载，失败后会清除共同存档确认，双方保持暂停并要求按 F6 退出后重新联机，已经发生的本地写盘无法自动撤销。恢复联机后重新共同存档。

这套机制仅用于 **Steam 双人联机**，双方须使用相同游戏、Mod 和协议版本。本地双开工具的两个窗口共用同一份存档，因此关闭共同写盘及共同回档，不能用于验证此功能。Steam Deck / SteamOS / Proton 仍未验证。

### 一个人测试：双开

双击 `BepInEx\plugins\SilverPinesCoop\coop_local_test.bat`：它先备份显示设置和存档，再用你自己的账号启动两个游戏副本，
并带上启动参数 `--coop-local`。这两个副本不走 Steam 大厅，而是通过 127.0.0.1 的 UDP（默认端口 27960/27961）直接互连。
启动时设置的 `SteamAppId` 环境变量是本作自己的 AppID，和 Steam 启动游戏时设置的一样，所以直接启动 exe 不会被
`RestartAppIfNecessary` 转回 Steam。两个窗口会自动排成左右两半；关掉两个窗口后，脚本会还原显示设置，并询问是否还原存档。
这可以验证本机 UDP 下的消息收发、二进制格式、插值、房间同步及 2P 傀儡绘制；不覆盖 Steam 邀请、大厅、P2P 会话、中继和可靠传输。

按键、Tick 频率、插值延迟、人数、双开端口等在 `BepInEx/config/com.riyelsinix.silverpines.coop.cfg` 里改。

## 构建

需要 .NET SDK（目标框架为 .NET 6；构建验证使用 SDK 8.0.426 和 10.0.301）：

```bash
dotnet build -c Release
```

默认引用游戏目录下 `BepInEx/core` 和 `BepInEx/interop`，后者要在装好 BepInEx 后第一次启动游戏时才会生成。
没启动过也能编译：用离线生成的 interop，命令行覆盖路径：

```bash
dotnet build -c Release -p:BepInExCore=<BepInEx be.790 解压目录>\BepInEx\core -p:InteropDir=<离线 interop 目录>
```

`tools/make_dist.py` 打包给第二位玩家用的 zip（BepInEx + Unity 基础库 + 插件 + 安装说明），输入应是干净的 BepInEx 官方解压目录。`tools/prepare_release.py` 可整理已验证的安装包并生成插件单独包和 SHA256 校验文件。游戏生成的 interop、游戏本体、存档和构建产物不提交到源码仓库。

无需游戏即可运行的两套测试（.NET SDK 8 及以上）：

```bash
dotnet run --project tests/SaveSyncHarness/SaveSyncHarness.csproj -c Release   # 共同存档状态机，35 项
dotnet run --project tests/NetCoreHarness/NetCoreHarness.csproj -c Release     # 网络核心，13 项
```

前者直接编译生产状态机，以模拟事件和可靠消息队列验证协调流程；后者编译 `src/Net/Core` 与 UDP / 内存回环传输，覆盖
SPSC 环形队列、网络线程桥接（顺序、背压不丢包）、握手、0.7.0 字节级线格式、错误通道/未知类型/截断包、掉线与超时、
不可靠丢包注入，以及真实 127.0.0.1 UDP 双端链路。原生钩子、实际写盘、Steam 传输与场景加载仍需双人 Steam 实测。

## 设计

### 运行时结构（参照 Vespera 重构）

网络与运行时按 [Vespera](https://github.com/Siiocc/vespera) 的分层重写（C++ 引擎的设计移植成 C#，线格式不变，仍是协议 6，可与 0.7.0 互连）：

```text
CoopHost (MonoBehaviour，帧宿主：只转发 Update / OnGUI / 退出)
 └─ CoopRuntime (RuntimeContext：持有全部子系统，按依赖顺序拆除)
     ├─ ITransport          SteamLobbyTransport | LocalUdpTransport | LoopbackTransport(测试)
     ├─ NetBridge           游戏线程 <-> 网络线程，两条无锁 SPSC 环形队列；Steam 走游戏线程同步模式
     ├─ CoopSession         消息总线：成员表、Hello/ChangeRoom 握手、按类型分发、按类型计数
     ├─ Puppet / LocalPlayer
     └─ 同步模块            WorldSync EnemySync PauseSync SaveSync CutsceneSync FollowSync ProgressSync
                            （依赖 ICoopHost / ICoopNet 接口，不再依赖单例组件）
```

- **`src/Net/Core` 不引用 Unity、BepInEx 或 Steam**，所以能在离线测试里原样编译运行。
- **传输负责成员关系**：Steam 大厅成员、双开时另一个窗口的第一个数据报，都变成 PeerConnected / PeerDisconnected 事件；
  会话层只看事件，不关心是哪种传输。
- **线程隔离**：双开 UDP 链路的收发在后台网络线程，游戏帧里只碰队列；入站环满时网络线程把事件留在有界积压区，可靠消息不丢。
  Steam 属于游戏（手动回调分发），所以 Steam 传输标记 `RequiresGameThread`，桥接器在游戏线程同步驱动，发送直通，调用方仍能拿到失败结果。
- **没有照搬 Vespera 的过图屏障**（SceneTransitionBarrier）：本作两名玩家可以各在不同房间，剧情跟随是 `FollowSync` 自愿触发的，
  所以房间只做通告。
- 状态栏多了一行网络计数：发送/接收包数、失败数、收包到游戏线程的 p50 延迟。

### 游戏侧

- **Steam 是游戏自己的。** 游戏用 Steamworks.NET 20.1.0（SDK 1.53a），自己初始化 Steam（AppID 2333000）。一个进程只能绑定一个
  AppID，所以没法在游戏里切到 480（Spacewar），插件直接用游戏当前的会话。两人都拥有本作，邀请、大厅、中继都按本作走，
  不会混进 Spacewar 的公共大厅。插件通过 flat API（`SteamNative`）调用游戏已经加载的 `steam_api64.dll`，进程里始终只有一个 Steam 会话。
- **回调。** 游戏的 Steamworks.NET 是手动分发模式：`CallbackDispatcher.RunFrame` 用
  `SteamAPI_ManualDispatch_GetNextCallback` 把所有回调都取走，IL2CPP 构建里也没有大厅回调对应的 `Callback<T>`。
  `SteamCallbackPump` 对这个导出函数做 native detour：遇到我们关心的回调（333/504/506/1251/1252）复制一份，
  再原样交还给游戏。我们自己的 call result（CreateLobby → `LobbyCreated_t`、JoinLobby → `LobbyEnter_t`）跟
  Steamworks.NET 一样，从 `SteamAPICallCompleted_t` 里用 `GetAPICallResult` 取。
- **传输。** 只用 `ISteamNetworkingMessages`，不用废弃的 `SendP2PPacket`。会话请求只接受当前大厅成员的；成员表可能还没刷新时，会先刷新再判断。
  通道 0 不可靠（`UnreliableNoNagle`），通道 1 可靠，两者都带 `AutoRestartBrokenSession`。
- **同步“画出来的东西”，不同步 Animator。** 玩家的精灵由 PlayMaker 和各个 anim node 驱动，Animator 状态复现不出画面。
  所以每个 Tick 记录玩家每个 SpriteRenderer 的精灵名、相对位置、旋转/缩放（由 `localToWorldMatrix` 分解，镜像父节点下也对）、
  排序和颜色，接收端照着画。精灵按名字查本地资源，所以两边都装了奶蛙 mod 时，傀儡自然也是奶蛙。
- **房间 = 关卡。** 关卡是 Addressables 场景，和常驻的 utility 场景叠加加载，所以 active scene 不可靠。
  房间标识取 `GlobalReferences.Anchors.Generic.ActiveLevelMetadata.Item.SceneFileName`。访问前先检查 `GlobalReferences.Loaded`，
  因为 `Instance` 在资源没加载时会同步加载它。
- **插值。** 傀儡渲染比最新快照晚 `InterpolationDelay`（默认 0.1 s）：根位置在前后两帧快照之间插值，部件取较早那帧。

- **世界同步（`WorldSync`）。** 游戏的存档层是 `PersistentDataStore.Data.m_dataEntries`：每个有状态的物体（门、拾取物、
  可交互物、触发器、谜题、升降台……）都有一条 GUID 开头的条目，`Data` 是该组件的小 `PersistentData` 类，物体在状态变化的当下
  就会写它。每 0.25 s 用 IL2CPP 运行时 API 直接读这些条目的值字段（基础类型、枚举、可直接复制的结构体），哈希有变化就把字段字节
  发出去。对方写进同一 GUID 的条目（没去过的房间就新建条目和数据对象），再让已加载的物体
  （`PersistentDataIdentifier.UpdateFromDatastore`，先清掉它的“已读取”标志）重新读取：门的 `ReceiveDataStoreEntry`
  会调 `SetDoorState`，拾取物会 `ItemPickedUpHide`。重新读取后会重设基线，所以不会来回回传。角色和 AI 的状态
  （血量、位置、复活计时）不走这条路。
- **剧情变量。** `PersistentDataStore` 的持久 bool 变量（`BaseVariable<T>.m_value`），按 `GetPersistentID()` 同步；
  数值变量默认不同步（可能是按玩家计的数），可在配置里打开。
- **怪物（`EnemySync`）。** 同房间里、挂在 `PersistentDataIdentifier` 下的 `CharacterHealth`（关卡里摆放的怪，两边 GUID
  一样）。本地血量下降就发 `MonsterDamage` 差值；对方用 `CharacterHealth.Health` 的 setter
  扣血，到 0 时走游戏自己的死亡流程（`OnDead`、死亡事件）。同时受击时可能遗漏尚未上报的本地伤害，见「已知限制」。
- **暂停 / 过场（`PauseSync` / `CutsceneSync`）。** 各方发送本地是否打开暂停菜单（`GameMenu.SystemMenu | OptionsPage`）、
  是否在过场中（`GameCutsceneManager.CutsceneActive` 或视频过场）。远端状态显示在对应傀儡上方，不改变本地时间缩放。
  过场开始时，把正在播放的 `PlayableDirector` 按“场景:层级路径”发出，同房间的人从同一时间点播放。
- **共享储物箱。** `PersistentDataInventory` 的物品列表按物品定义 GUID、运行时类型和值字段同步；房主协调快照并在连接时下发初始内容。
  主背包使用另一种 `PersistentDataMainInventory`，不会被共享。并发整理同一储物箱尚无冲突合并，建议一人操作完成后另一人再打开。
- **切窗口不暂停。** `Team17.Suspend.SuspendService.OnFocusChanged` 失去焦点时会挂起游戏（弹暂停菜单）。联机或双开时，
  native detour 丢掉“失去焦点”这一次调用。获得焦点照常处理，服务内部的计数在 0 处截断，所以不会失衡。
- **共同存读档（`SaveSync` / `SaveLoadHook`）。** 原生 detour 接管 `SaveDataManager.SaveGameInSlot`、`LoadGameFromSlot` 和 `LoadMostRecentSave`。
  房主分配会话标识和操作编号，双方先准备，再执行各自的本地 API，通过游戏的保存成功/失败及重载完成事件确认结果；共同完成后才提交 checkpoint。
  重新联机时校验持久化的 checkpoint 标识、搭档、槽位和本地 profile；会话及操作编号用来拒绝过期消息。不会跨机器复制 profile 文件。
- **2P 不闪、不消失。** 傀儡沿相机视线方向后移 0.05（`PuppetDepthOffset`），两个角色重叠时排序稳定；精灵在换房间后第一次
  查不到时，把所有已加载精灵建一次索引，查不到的帧保留上一帧（之前疾跑时对方会消失：这一帧本地还没画过，最多要等 2 秒才找到）。

## 协议（ProtocolVersion 6，小端，第一个字节是 `PacketType`）

| 类型 | 通道 | 内容 |
|---|---|---|
| `Hello` = 1 | 1 | u16 协议版本、mod 版本、游戏版本、u32 房间 hash、房间名、关卡资源 GUID |
| `PlayerState` = 2 | 0 | u32 序号、u32 房间 hash、u8 标志、3×f32 位置、u8 部件数，每个部件 27 字节：u32 路径 hash、u32 精灵名 hash、3×half 偏移、half 旋转、2×half 缩放、i16 排序、u8 翻转、RGBA |
| `ChangeRoom` = 10 | 1 | u32 房间 hash、房间名、关卡资源 GUID、u8 标志（1 = 剧情传送） |
| `MonsterDamage` = 11 | 1 | u32 怪物 id（GUID 的 hash）、f32 掉血量、u8 类型、2×f32 命中点（未用） |
| `PauseState` = 12 | 1 | u8 标志：1 暂停菜单，2 过场 |
| `WorldEntry` = 13 | 1 | 条目 key、类所在程序集、命名空间、类名（嵌套类用 `外/内`）、u16 长度 + 值字段字节 |
| `StoryFlag` = 14 | 1 | u8 种类（0 bool，1 int，2 float）、持久 id、u64 值 |
| `CutsceneStart` = 15 | 1 | u32 房间 hash、`场景:层级路径`、f64 播放时间 |
| `SharedInventory` = 16 | 1 | 持久 key、物品数；每件物品含类型、定义 GUID、可序列化值字段 |
| `ProgressBegin` = 17 | 1 | u32 传输 id、u32 压缩长度、u32 原文长度、u16 分块数、32 字节 SHA-256 |
| `ProgressChunk` = 18 | 1 | u32 传输 id、u16 序号、u16 长度、数据（gzip 后的「拾取物 GUID 列表一行 + 存档 JSON」） |
| `Checkpoint*` = 20…33 | 1 | 共同存档会话、请求、准备、就绪、执行、结果确认、完成、取消及死亡通知；携带会话与操作标识，按消息附加 checkpoint 标识和槽位 |

hash 都用 UTF-8 FNV-1a（`Packets.Hash`），保证两台机器算出来一致。新的可靠消息在 `CoopRuntime.RegisterHandlers` 里用
`CoopSession.RegisterHandler(type, handler)` 接收，模块通过 `ICoopNet.SendReliable` / `BroadcastReliable` 发送。

## 已知限制 / 下一步

- 怪物的 AI 和位置各算各的：每边的怪只追自己世界里的玩家，只有血量和死亡是共享的。要真正共享怪物，需要由房主模拟，
  另一边只驱动“怪物傀儡”，并让 AI 能把远端玩家当目标，这是下一步。
- 加入时和按 F11 时以发送方进度为准，接收方先于发送方推进过的共享状态会被覆盖（个人数据除外）。从未加载过、只靠交互命令识别的拾取物，若双方都没见过，可能仍按发送方状态处理。
- 双方同时伤害同一怪物时，收到远端伤害可能覆盖本地尚未发送的伤害基线，伤害叠加和双方血量一致性不能保证。
- 运行时生成的东西（掉落物、刷出来的怪）两边 GUID 不同，不同步。个人背包、地图、血量各人是各人的；同一储物箱请避免同时整理。
- 对方的手电光束（3D Light）不会显示，只显示精灵。
- 暂停与过场同步需要继续覆盖具体场景测试，不保证所有过场都完整同步。
- 不同游戏/协议版本目前只记录警告，不会阻止加入大厅；共同存读档会检查游戏、Mod 和协议版本，一致后才可使用。
- 0.4.0 的共同存档、死亡自动回档和断线恢复，以及 0.5.0 的储物箱同步与角色状态提示，尚未经过真实双人 Steam 联机验证。共同保存不会复制房主的历史世界；写盘之后失败也无法自动恢复被覆盖的槽位。
- 该安装包面向 Windows x64；SteamOS/Proton 和原生 Linux 尚未验证，不能沿用奶蛙资源包的 Steam Deck 兼容结论。

## 文件

| 文件 | 作用 |
|---|---|
| `src/Plugin.cs` | 插件入口、配置 |
| `src/Steam/SteamNative.cs` | Steam flat API 绑定（绑定到已加载的 steam_api64.dll） |
| `src/Steam/SteamCallbackPump.cs` | GetNextCallback detour、call result |
| `src/Runtime/CoopHost.cs` | MonoBehaviour 帧宿主，把 Update / OnGUI / 退出交给运行时 |
| `src/Runtime/CoopRuntime.cs` | 运行时上下文：组装传输、桥接、会话、傀儡与同步模块，按键、状态栏文本、有序拆除 |
| `src/Runtime/CoopOverlay.cs` | IMGUI 状态栏、提示、队友头顶状态 |
| `src/Runtime/ICoopHost.cs` | 同步模块可用的宿主服务（提示、存档锁、队友位置） |
| `src/Net/Core/ITransport.cs` / `NetTypes.cs` | 传输接口、事件、发送方式、统计 |
| `src/Net/Core/NetBridge.cs` / `SpscQueue.cs` | 游戏线程与网络线程的无锁桥接、延迟采样 |
| `src/Net/Core/CoopSession.cs` / `ICoopNet.cs` | 消息总线：成员、握手、分发、计数；模块看到的网络接口 |
| `src/Net/Transports/SteamLobbyTransport.cs` | Steam 大厅 + SteamNetworkingMessages |
| `src/Net/Transports/LocalUdpTransport.cs` | 双开测试：127.0.0.1 UDP 对连（代替 Steam 大厅） |
| `src/Net/Transports/LoopbackTransport.cs` | 内存回环（测试用，可注入丢包） |
| `src/Net/Packets.cs` | 包类型、通道/发送方式、hash、`MonsterDamage`、`PacketWriter` |
| `src/Sync/PlayerSnapshot.cs` | `PlayerState` 序列化 |
| `src/Sync/LocalPlayer.cs` | 找本地玩家/当前房间，采集精灵；精灵、材质缓存 |
| `src/Sync/Puppet.cs` | 2P 傀儡：快照缓冲、插值、绘制 |
| `src/Sync/WorldSync.cs` | 世界同步（存档条目）+ 剧情变量 |
| `src/Sync/EnemySync.cs` | 怪物伤害 / 死亡同步 |
| `src/Sync/PauseSync.cs` / `CutsceneSync.cs` | 暂停 / 过场同步 |
| `src/Sync/SaveSync.cs` | 双方共同存读档协调、死亡回档、checkpoint 校验与恢复 |
| `src/Sync/FollowSync.cs` | 剧情传送识别、自动跟随、F10 传送到队友 |
| `src/Sync/ProgressSync.cs` / `ProgressTransfer.cs` | 整份进度发送、合并个人数据、走游戏读档流程载入；分块、压缩与校验 |
| `data/pickup_guids.txt` | 从全部关卡场景提取的拾取类物体 GUID（`tools/scan_pickup_guids.py`，需 UnityPy），内嵌进插件，未加载的房间也能按人计 |
| `src/Game/Il2CppRaw.cs` | 用 IL2CPP 运行时 API 直接读写数据类的值字段、List 内部 |
| `src/Game/GameAccess.cs` | 菜单标志、过场标志、TimeScaleManager、存档存储 |
| `src/Game/FocusPauseHook.cs` | 切窗口不暂停（SuspendService.OnFocusChanged 的 detour） |
| `src/Game/SaveLoadHook.cs` | 接管游戏存读档入口，协调执行时绕过自身拦截 |
| `src/LocalTest/TestWindow.cs` | 双开测试：窗口排成左右两半、标题标明窗口 1/2 |
| `tools/coop_local_test.bat` / `.ps1` | 双开测试启动器（备份/还原显示设置和存档） |
| `tools/make_dist.py` | 打包给其他玩家的安装 zip |
