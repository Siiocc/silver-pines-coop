Silver Pines Coop **1.0.0** 正式里程碑版本发布！本版本完成了面向长期可维护性与稳定性的底层全栈架构重构（仍为协议 6，与 0.7.0 线缆格式字节级兼容）。

**网络与运行时分层重构（Vespera 架构对齐）。** 移除了原先超过千行的单体 `SteamNetManager` 与 `LocalLink`，彻底拆分为四层低耦合组件：
- `src/Net/Core/`：纯 .NET、无 Unity 依赖的传输抽象与会话层（`ITransport`、无锁单生产者单消费者环形队列 `SpscQueue`、支持游戏线程同步/独立网络线程异步双模式的 `NetBridge`、`CoopSession` 与 `ICoopNet`）；
- `src/Net/Transports/`：三个可插拔后端——`SteamLobbyTransport`（游戏线程同步泵，兼容宿主 SteamAPI）、`LocalUdpTransport`（独立网络线程异步收发）与 `LoopbackTransport`（确定性离线测试后端）；
- `src/Runtime/`：极薄的 Unity 宿主组件 `CoopHost`（仅负责生命周期桥接）、集中管理各子系统有序启停的 `CoopRuntime` 与独立状态浮层 `CoopOverlay`；
- 各业务同步模块（`WorldSync`、`SaveSync`、`ProgressSync`、`FollowSync`、`PauseSync`、`CutsceneSync`、`EnemySync`）全面面向接口 `ICoopHost` / `ICoopNet` 编程。

**测试与实机验证：**
- Release 构建 0 警告 0 错误；
- 离线自动化测试 **48/48 全部通过**（新增纯 .NET 网络层测试 `NetCoreHarness` 13 项 + 既有 `SaveSyncHarness` 35 项）；
- `sp-compat` IL2CPP 元数据成员与签名检查 **131/131 全部通过**；
- Windows x64 / Steam build 26489514（Unity 6000.3.15f1）本地双开实机验证通过：独立网络线程 `NetBridge` 零报错运行，双端握手、场景同步、双向 F10 传送、F11 整份进度传输（81 KB / 161 条存档条目，正确保留个人拾取物与角色记录并重载关卡）与优雅退房均正常完成。

适用 Windows x64 / Steam build 26489514（也兼容 25964535）。遇到问题请附上双方的 `BepInEx\LogOutput.log`。
