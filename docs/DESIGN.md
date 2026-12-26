# THOIFNet 联机实现设计参考

当前版本为 **v1.2.5 · 协议 32**。游戏 1.0.99 的联机适配和测试边界见[兼容性报告](COMPATIBILITY-1.2.5.md)，快照格式、房间设置和 DLC 握手见[网络说明](NETWORK.md)。[优化方案](PLAN-1.2.5.md)列出了复核方法。

下文先记录 **v1.1.0 · 协议 25** 的入口与会话切换，再保留 0.5.1 时期的协议 8 设计基线。v1.1.0 与 v1.0.4 · 协议 24 联机不兼容，双方需一起升级。勇者配对、存档与玩法流程见 [勇者模式迁移计划](THOIFNet-Hero-Coop-Migration-Plan.md)。版本变化和验证状态见 [CHANGELOG](../CHANGELOG.md) 与 [进度记录](PROGRESS.md)。

v1.2.5 支持 Steam 1.0.99，BuildID 27512662。原版 `Assembly-CSharp.dll` SHA-256 为 `80cb9821baea5df435ad1708d90372dfc0254af451ffb7a4006d2cc6f2e1974b`。`Plugin.InitializeNetworking` 与 `scripts/Install.ps1` 校验该指纹，连接密钥也校验协议号和双方 DLL。[旧版兼容性报告](COMPATIBILITY-1.2.3.md)保留 1.0.96 时期的记录。

用户研究报告仅作架构参考，未执行其中任何面向外部的建议。

## v1.1.0 房间、外观与首营切换

- `CoopLobbyPage` 与 `CoopLobbyArt` 从主菜单「勇者模式」打开原版图鉴手账。房间外有「创建房间」「加入房间」「外观设置」「单人游戏」，房间内有「联机房间」「外观设置」「联机设置」。Esc 或手柄 B 返回，入房后先确认。主菜单初始化按钮时异步加载手账并复用页面，主动离房、断线或被请离后保留纸纹。
- `NetworkSession.Lobby` 处理直连房间的准备、开局倒计时、满员拒绝和请离。房主可请离未准备的客机并限制该来源 IP 在本次房间重连。连接密钥为 `THOIFNet/{协议}/{游戏哈希}/{Mod 哈希}`。F8 房间入口和连接口令已移除。
- `PlayerMarkers` 保存独立的 P2 换色（默认关闭）、P1 / P2 箭头和人物描边，以及五种 P2 配色。手账「外观设置」与 `CoopPauseMenu` 的「设置 → 联机设置」共享这些本机设置。暂停页复用原版设置行的布局，并嵌入正常、选中和按下三张手绘贴图。每次首次生成配色或轮廓时，独立读取并处理原图，缓存生成的纹理和材质，离房时释放。
- `HeroCamp.Compass` 管理首营地图仪邀请与确认。`NetworkSession.Expedition` 在有序控制通道上协调 `HeroToBoss` 和 `BossToHero`；进 Boss 合作前等待首营记录提交。战后回同一个首营并自动重开罗盘，关闭罗盘恢复双方勇者槽及首营控制。
- 客机显示双方准备状态并回执后，双方分批预载首营与玩家依赖，房主同时预载图鉴。对话同步使用原版资源键。客机在营地显示双方飞行拖尾；退出远征和勇者首战后的配装状态均有定点回归。诊断层默认 `DebugOverlay=false`。

[房间与网络流程](NETWORK.md) · [原版复用记录](NATIVE-REUSE-1.1.0.md) · [验证范围](VALIDATION.md)

## 协议 8 设计基线（历史）

### 模块划分

| 文件 | 职责 |
|---|---|
| `Plugin.cs` | BepInEx 入口、房间创建/加入、离房收尾、版本常量 |
| `NetworkSession.cs` | LiteNetLib 连接、消息分派、输入收发、MTU 校验、断开处理 |
| `Protocol.cs` | 消息枚举、输入/姿态/光束的线格式与边界校验 |
| `NetworkTiming.cs` | 主机时钟偏移估计、抖动缓冲、播放时刻推进 |
| `WorldReplication.cs` | 实体创建/回收/姿态缓冲、快照广播、相机与预测偏移应用 |
| `CoopSession.cs` | 战斗会话生命周期、原版流程改写、结果判定、离房清理 |
| `ActorContexts.cs` / `AsyncActorContexts.cs` / `ActorFields.cs` | 双角色上下文切换、async 续体归属、强类型字段访问器 |
| `EquipmentLobby.cs` | 配装校验、版本号、准备与预热屏障 |
| `EncounterCatalog.cs` | Boss/挑战/练习目录、强度与槽位预算、原版关卡配置注入 |
| `ClientPrediction.cs` | P2 水平位移与冲刺表现预测（不创建战斗模拟） |
| `BattleHud.cs` | 只读 HUD 适配器，采样原版数据并以独立 UGUI 绘制 |
| `BattleMusic.cs` | BGM 资源键捕获、客机本地加载与播放校对 |
| `CombatTips.cs` | 原版阶段宣言/无敌警告的 UI 化播放 |
| `SceneEnvironment.cs` | 场景渲染节点登记、阶段环境同步、精灵变化 |
| `BattleVisuals.cs` / `EquipmentRuntime.cs` | 战斗表现与装备对象的资源键登记、客机侧拦截与重建 |
| `RoundPresentation.cs` | 原版开场/决着/失败演出，双方完成信号驱动 |
| `EncounterUI.cs` / `EquipmentUI.cs` / `NativeLobbyPage.cs` | 复用原版罗盘与配装书页，剥离原版回调后接管交互 |
| `ClientPresentation.cs` | 客机战斗入口拦截、遮罩清理、场景加载钩子 |
| `Performance.cs` / `Diagnostics.cs` / `CameraDiagnostics.cs` / `ActionDiagnostics.cs` | 分项计时、快照导出、镜头与动作轨迹 |
| `ActorCallbacks.cs` | 事件/定时器/子弹碰撞的归属捕获与复用 |
| `PlayerCollision.cs` | 冲刺/飞行期间两名玩家的碰撞体互斥 |
| `RenderBuffer.cs` | 姿态环形缓冲与插值采样 |
| `PlayerBeamView.cs` | 客机玩家光束的层级与姿态应用 |
| `*Test.cs` | 仅隔离模式运行的定点验证 |

### 会话生命周期

```text
主菜单 → 创建/加入房间 → Boss 选择（房主操作，客机只读）
      → 房主"立即启程" → 双方原版配装书页（各自独立）
      → 双方确认 + 资源预热完成 → 自动开战
      → 原版 Battle Start → 战斗（主机判定）
      → 决着 / 满身疮痍 → 双方演出完成 → 自动回配装（保留关卡与搭配）
      → 任一方返回选关 / 离房
```

- **选关**：`EncounterUI` 克隆原版 `CompassPanel`，移除侧标签与翻页订阅，只保留 Boss/阶段/整场/挑战。Boss 页无返回按钮，B/Esc 不返回主菜单。
- **配装**：`EquipmentUI` 克隆原版 `FuKaDaoJuPanel`，只读取配置、语言、图片和卡片布局；不创建会运行存档、教学或全局事件的原版控制器。
- **确认语义**：确认后进入只读等待，"确认"变"取消确认"。任一方返回都会取消双方确认和预热、保留搭配、回 Boss 页。旧确认因版本号不匹配而失效。
- **预热屏障**：`Warmed[]` 必须等于当前 `Revision` 才允许开战；`BothReady` 同时要求双方搭配通过校验。

### 协议 8 消息与投递

历史基线使用 LiteNetLib UDP，最多两人。

### 消息类型

共 31 条（1–31 连续编号）：`Begin`、`Ready`、`Input`、`Spawn`、`Despawn`、`Snapshot`、`Result`、`Leave`、`Pause`、`Visual`、`Hud`、`Environment`、`InputEdges`、`InputAck`、`Action`、`PlayerState`、`Loadout`、`Lobby`、`LobbyReady`、`Music`、`Prepare`、`CombatTip`、`EffectState`、`TestCue`、`PlayerBeam`、`EnvironmentSprite`、`PreparationBack`、`Presentation`、`PresentationDone`、`PauseRequest`、`RestartRequest`。其中 `TestCue` 只在测试构建里可用，生产构建收到即抛 `InvalidDataException` 并断开。

### 通道与投递

| 通道 | 投递方式 | 内容 |
|---:|---|---|
| 0 | 可靠有序 | 房间、配装、准备、开始、结算、暂停、音乐、离房、演出 |
| 1 | 可靠有序 | 实体创建/回收、精灵变化、光束显隐、阶段环境、效果状态 |
| 1 | 不可靠 | 数值快照、玩家光束连续姿态 |
| 2 | 可靠有序 | 按下/释放边沿、执行结果、短动作事件 |
| 3 | 不可靠（最新值） | HUD、环境常规值、玩家状态 |

### 发送频率

| 内容 | 频率 | 实现 |
|---|---:|---|
| 玩家、相机、活跃光束 | 30 Hz | `nextCritical=now+1f/30` |
| 普通实体快照 | 20 Hz | `nextSnapshot=now+.05f` |
| HUD / 环境 | 10 Hz | `nextHud=now+.1f` |
| 输入样本 | 60 Hz（通道 0，不可靠，含最近 3 帧历史） | `nextInput=now+1f/60` |

实际刷新率受帧率约束。

### 报文与编码

- 最大应用数据报 `MaxDatagram=1100`；实际上限取 `peer.GetMaxSinglePacketSize`。最新值类消息（HUD/环境/玩家状态）超限时丢弃并只记一次警告，因为它在帧循环里发送、抛出会中断整帧；快照按 MTU 切包重发。
- 输入样本定长 26 字节；创建描述含固定资源、44 字节姿态基准与精灵名。
- 高频节点最小姿态 10 字节（标志位 + 绝对 XY）；仅当不同于创建基准时才附加 Z、旋转、缩放、颜色、动画索引/时刻。
- 姿态标志位高位保留，出现未知位即拒绝；四元数模长必须落在 0.99–1.01。

### 边界校验

这是唯一的外部数据边界，校验失败即记录并断开：

- 长度：`Protocol.Require` 逐段检查，尾部多余字节视为长度不匹配。
- 数值：`Protocol.Float` 拒绝 NaN、Infinity 和绝对值超过 1e6 的值。
- 枚举：未知消息类型、未知操作位、越界光束相位一律抛 `InvalidDataException`。
- 字符串：先读长度前缀，超过上限直接拒绝，解码失败转 `InvalidDataException`。
- 序列号：连续值按 `Protocol.Newer` 丢弃旧包；可靠生命周期保持完整。
- 客机发往房主的消息只有 10 类（`Ready`、`Input`、`InputEdges`、`Loadout`、`LobbyReady`、`PreparationBack`、`PresentationDone`、`PauseRequest`、`RestartRequest`、`Leave`），其余一律拒绝；房主发往客机的消息由 `switch` 的 `default` 拒绝未枚举类型。两侧清单分别维护在 `NetworkSession.Receive` 的两个分支里，以代码为准。
- 校验失败一律记录并断开连接；分派过程中抛出的其他异常同样结束会话，不会让连接停在既不断开也不工作的状态。

## 双角色独立性

主机创建两套原生 `Player`、物理、状态机与临时 `PlayerData`：

- P1 使用 `CurSave1Data.Data`；P2 为 `Instantiate(Template)`，并由 `EquipmentCatalog.Apply` 注入各自搭配。
- 初始化时通过 `ActorFields` 生成强类型字段访问器；作用域保存并恢复 `Player`、`InputMgr`、`SpellChange`、`PlayerNormal` Q/E 使用计数、`PlayerEmitterA` 蓄力连击、`BEIceShield` 槽位标记及 `PlayerAttack` 特殊攻击状态。嵌套作用域不重复分配。
- 角色方法、事件、定时回调、子弹碰撞及 `async void` 续体都会恢复所属角色。续体是值类型 `MoveNext`，直接读 IL 里的 `<>4__this` 字段，避免 Harmony 对结构体装箱处理的问题。
- 增益效果从 `BaseBuff.Owner.Mono` 定位角色；归属玩家的通用发射器与运行时激光也维护角色上下文。
- 空投在异步加载前捕获角色与轮次，加载完成后再定位该角色；离房或旧轮次不会创建物资。
- P2 的 Spine 以 `R=0.8, G=0.65` 着色区分。

## 播放时钟与预测

**时钟**（`NetworkTiming`）：

- 主机周期发送本地时刻；客机用 `host + rtt*0.0005 - local` 估计偏移，并以 2% 步长收敛。
- 抖动缓冲从 75 ms 起，随抖动在 50–120 ms 之间调整，步长受限。
- 播放时刻按 90–110% 速度追赶目标，单调推进，不回跳。
- 推进量用实际轮询间隔，避免加载长帧或前次轮询中已过去的时间被重复计算。

**预测**（`ClientPrediction`）：

- 只预测水平位移与冲刺表现，参数取自本机原版 prefab 与主机动态参数。
- 使用场景静态边界做 `ContactFilter2D` 碰撞，不创建客机战斗 `Player`、碰撞体或伤害模拟。
- 未确认位移超过 0.15 秒即停止累加。
- 收到确认后移除已处理输入、重放剩余位移，误差以平滑方式消除。
- 死亡、不可操作、传送及轮次切换立即应用权威结果，清空待确认队列。

## 世界复制

`WorldReplication` 维护 `native`（主机原生对象）与 `replicas`（客机副本）两张表：

- 实体类型：玩家、Boss、子弹、特效、危险物、装备、战斗表现。
- 每个实体持有创建基准姿态数组，后续增量包以基准为参照，丢失前一快照不影响恢复。
- 表现实体、姿态缓冲与渲染引用一起复用；回收进池而非销毁。
- 生成、剥离脚本与初始化骨骼在客机主线程的创建预算内处理，收包回调不加载资源。
- 骨骼设为 `ManualUpdate`，每帧 `Update(delta)` 推进一次物理，`BeforeApply` 钉住网络轨道时刻，再 `LateUpdateMesh()`；切换动画清除旧混合与附件状态，传送时重置物理。
- 客机删除射线伤害等战斗脚本，保留粒子/拖尾表现。

**玩家光束**（`PlayerBeamView`）：保留原层级——根节点用世界姿态，`PlayerJG` 及其必要祖先用局部姿态，随后更新渲染节点与粒子。显隐边沿走可靠通道，连续姿态走不可靠通道。

**场景环境**（`SceneEnvironment`）：登记战斗场景的渲染节点与灯光，阶段环境可靠同步，常规值按主机时间播放。客机在应用相机后再处理背景跟随，阻止原版 `CameraShakeMgr` 对同步位置的重复清零。

**HUD**（`BattleHud`）：只读适配器固定本人 P1/P2，使用原版雪花精灵、字体与匹配原版位置的独立 UGUI 布局。关闭被接管的原血量分支及绘制组件并清除渲染缓存；离房恢复原开关。消耗样式在不可交互、透明的原版 UI 副本上只调用 `SetCost` 读取，不触发装备、消耗或存档流程。

**BGM**（`BattleMusic`）：房主捕获原版 `AudioSource` 与资源键；客机加载本地 `AudioClip`，使用原版音乐混音组。曲目/暂停切换可靠发送，周期性校对轨道、采样位置、音调、循环及渐变音量；保留各自混音设置，结束或离房时清理源与未完成的旧加载。

## 装备系统

`EquipmentCatalog` 从本体配置筛选：武器 `type==1`、道具 `type==0 && id>=100`、徽章 `30<=id<100`、符卡 `0<id<30`，均要求 `tuJian==1` 且条件不含 DLC。具体条目见 [装备清单](EQUIPMENT.md)。

- 每人一把武器、Q/E 两个符卡槽、两个徽章槽，固定五个道具槽；武器占一个道具槽。
- 校验项：槽位数量、物品属于本体、符卡/徽章槽类型、武器唯一、同一玩家不得重复装备、道具槽不越界、强度点不超上限。
- 道具 ID 以 `-actor*10000-i-10`、符卡以 `-actor*10000-i-1` 生成，保证双方实例不冲突。
- 联机 Boss 战均为 12 点基础强度，实际校验上限再加原版 MaxOverLoadCount。暂停编辑使用独立草稿，确认重开后两端重新预热。

## 关卡目录

`EncounterCatalog` 遍历 `cfgBoss` 中 `1<=id<=9 && id!=8` 的条目，共 8 个 Boss。挑战形态仅在原版实际存在（`group.challenge>0` 且关卡号落在 101–107）时开放，否则不提供。各 Boss 的阶段数与强度见 Boss 清单（早期历史记录）。

`Configure()` 把选定关卡注入原版 `GameManager` 字段（`CurPracticeGroupIndex`、`CurPracticeStageIndex`、`CurIndex`、`CurTaskId`、`CurTaskLevels`、`CurLevelIndex`），并清除 `HeroMode`、`BossMake`。整场战斗从该 Boss 起始阶段打到结束；练习在选中阶段结束后结算。

## 战斗判定与演出

- 战斗只在主机运行：客机侧 `BattleManager.OnEnter` 被前缀拦截，改为清理遮罩并发送 `Ready`。
- 结果由主机判定并经 `Message.Result` 广播；`CoopSession.Complete` 冻结时间、暂停音乐、停止 Boss 协程。
- `RoundPresentation` 只用原版视觉预制体播放开场/决着/失败，不运行原版 `BattleAfter` 或 `ReStart`。进度用非缩放时间驱动，双方各自完成后由主机推进阶段。
- 切景前重置演出，先停用再销毁；离房期间不重新发起开场，取消后的协程不再访问骨骼 UI。
- 演出协程内任何异常都会走 `RoundPresentation.Complete` 完成该阶段并记录日志。Unity 会吞掉协程异常，早期版本一旦抛错就再也不会置 `LocalDone`，房主会永久卡在开场/结算画面且暂停菜单被禁用，只能重启游戏。

## 单人阵亡与复活

两人各自独立血量，任一人阵亡不会立即结束战斗：

- `CoopSession.Die` 在所属角色作用域内关闭射击与操作、停用刚体，并**快照当时真正启用的碰撞体与渲染器**，然后只禁用这份快照。早期版本用 `GetComponentsInChildren(true)` 全量重开，把原版一直关着的眩晕指示物与无敌特效也打开了，表现为复活后身上多一个红点。
- 存活一方继续战斗；只有两人同时阵亡才结算失败。
- 15 秒后由主机在队友旁 1.5 单位处复活，满血、满能量、2 秒无敌。复活时按原版语义用 `player.历史阻力` 恢复 `linearDamping`，而不是死亡瞬间采样到的值 —— 击退致死时 `踢飞()` 已把该值改成击退阻力，写回会让角色永久发沉。
- 复活需逐项清除移动门控（`禁止移动`、`DDDDD`、`Dizzy`、`CantOparate`、`PauseOpen`、`m_Hiting`、`PlayerCantOprate`、`CanOpenPause`、`GameManager.CanOparte`），并按 `Static -> Normal` 重入状态机：`PlayerNormal.OnEnter` 在已是 `Normal` 时直接早退，不会执行 `EnterFree`，输入因此接管不上。
- 客机通过 `Message.PlayerState.dead` 得知队友阵亡并显示观战状态。

## 异常边界

游戏循环里的每一段都可能因为原版对象缺失而抛异常，因此：

- `Plugin.Update` / `LateUpdate` 的每个阶段各自 try/catch，单段失败不再中断同帧后续阶段，同一阶段只记一次错误直到恢复。
- `NetworkSession.Receive` 对协议错误与其他异常都断开连接，不会停在"既不断开也不工作"的状态。
- `Plugin.ExitRoom` 用内层协程 + 手动推进实现异常兜底（C# 不允许在带 catch 的 try 里 yield），无论成功失败都会清 `LeavingRoom` 并恢复面板；早期一旦抛错，`LeaveRoom` 会永久早退、网络停止轮询。

## 离房与清理

`Plugin.ExitRoom` 统一收尾，分两条路径但共用原版切景：

1. 战斗中离房：`CoopSession.Leave()` 内部已调用 `ChangeScenePrucedure(-2)`。
2. 选关/配装阶段离房：同样调用 `ChangeScenePrucedure(-2)`，等待主界面就绪。

两条路径之后都会显式复位主界面状态机：`m_Step = -1`、`m_ChangeCD = 0`、调用 `Step0()`。

> 这一步不能省。原版 `MainMenuPanel.DelayShow` 中 `m_Step = -1; Step0();` 位于 `FadeIn(...)` 之后，而该 `FadeIn` 可能因原版 DOTween 空目标补间抛异常而中断，导致 `Step0()` 不执行。此时 `m_Step` 保留上一页取值、`m_CurBtnListY` 保留旧按钮列表、`SceneMask` 维持黑色；用户看到的是"黑屏"，但主界面其实已加载，误按 Enter 会命中 `MainBtnList2[0]` 即"继续游戏"。另外 `CanEnterStep` 在 `m_ChangeCD > 0` 时拒绝进入，故需先清零。

`CoopSession.Leave` 依次执行：重置演出、保存性能报告、隐藏战斗面板、清理客机表现与音乐、销毁 Boss 与角色、切景、恢复原 `Save1–4` 对象与 `GameManager`/\`BattleManager\` 字段。

## 玩家间碰撞

两个原生 `Player` 同在 layer 11。原版是单机游戏，只有一个玩家，不需要区分两人，因此物理引擎把它们当成两个实心物体互相阻挡。

`PlayerCollision` 在任一玩家处于 `State.Sprint` 或 `State.Fly` 时，对双方 Root 下所有**启用的** `Collider2D` 两两调用 `Physics2D.IgnoreCollision(a, b, true)`；回到 `Normal` 即逐对恢复。Boss、弹幕、地形与平台的碰撞完全不受影响，因为只改了这一对碰撞体之间的关系。

状态判断放在 `CoopSession.Update()` 已有的角色作用域循环里。`Player.CurrentState` 与 `StateDic` 都是静态的，只在 `ActorContexts` 作用域内有效；若在 `PlayerCollision` 里再开一次 `Enter()`，会与主循环的上下文切换互相覆盖。

`Restore()` 在 `Die()` 与 `Leave()` 中调用，离房或阵亡不会残留忽略状态。

## 存档安全

三重保护，缺一不可：

1. **隔离目录**：隔离模式下用 Harmony 前缀改写 `CrossPlatformFileManager.GetSaveFilePath` 与 `BackupManager.InitializeBackupPath`，全部重定向到 `THOIFNet-TestSave/run-{guid}`；路径越界直接抛 `IOException`。
2. **运行时拦截**：`SessionSaveGuard` 在 `CoopSession.Active` 期间阻止 `SaveManager.SavePlayerData`；临时 `Save1–4` 对象在离房时还原为原引用。
3. **测试期写锁**：`Test-Game.ps1` 以 `FileShare.Read` 只读打开正式 `Save*.xml` 并全程持有，同时备份与记录前后 SHA-256 供比对。

游戏原版程序集不被替换，联机使用内存中的独立数据。

## 诊断

当前版本可从房间页「外观设置」或「暂停 → 设置 → 联机设置」保存诊断，输出分阶段 P95/P99、长帧、上下文与同步耗时、流量、RTT、快照年龄/间隔/丢包估计、输入确认、可靠积压与校正。使用实际计时与发行版可用的 [Unity ProfilerRecorder](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Unity.Profiling.ProfilerRecorder.html)；不可用计数器显式标记 -1。

原有 `SyncTicks` 范围是 network update + World.Update + music，分项计时与其重叠，不能相加当作总帧耗时。冲刺反馈计时从客户端输入回调到 Unity 帧渲染结束，未计入物理按键采样与显示器扫描，不是硬件端到端光电测量。

诊断按轮次、加载/进场/战斗/切换/暂停/结算保留样本；旧 HUD 尚未就绪时，客机阶段分类为进场，不沿用上一轮标签。

## 隔离测试

测试代码按**编译期**隔离，不进入发布产物：

| 构建 | 命令 | 内容 | DLL 体积 |
|---|---|---|---:|
| 生产（默认） | `Build.ps1 -GamePath <游戏目录>` | 排除全部 `*Test.cs`，无 `THOIFNET_TEST` 常量 | 439808 字节 |
| 测试 | `Build.ps1 -GamePath <游戏目录> -Test` 或 `Test-Game.ps1` | 编译全部测试代码，输出到 `src/THOIFNet/bin-test/` | 631296 字节 |

实现方式：

- `THOIFNet.csproj` 在 `THOIFNET_TEST!=true` 时 `<Compile Remove="*Test.cs" />`，并在该值为 `true` 时追加 `THOIFNET_TEST` 常量。
- 测试构建使用独立的 `-o src/THOIFNet/bin-test`，不会覆盖交付用的生产 DLL；`bin-test`、`obj-test` 已加入 `.gitignore`。
- 每个 `*Test.cs` 全文包在 `#if THOIFNET_TEST` 内，文件本身不参与生产编译。
- 生产代码对测试类型的引用逐处用 `#if` 隔离。少数需要"生产侧等价行为"的位置提供 `#else` 分支：
  - `RoundPresentation.Enabled`：生产为 `true`，测试保留 `!Plugin.Isolated || FrontendTest.Enabled`。
  - `ClientInputs.TestInputWanted()`：生产恒为 `true`，测试按隔离与测试开关判定。
  - `GameInput.Read` 的测试瞄准点：生产恒用鼠标世界坐标。
- `Message.TestCue` 在生产构建里改为抛 `InvalidDataException`，客机发来测试消息仍会被断开。

运行期行为：`Plugin.Initialize` 在非隔离模式直接 `yield break`，不进入测试分支。隔离模式在安装任何玩法补丁之前先建立存档边界；异常时终止进程而非继续。定点检查只服务必要回归与按主机时间配对的截图，完整体验由用户试玩。

`--thoifnet-isolated` 与 `--thoifnet-*` 命令行开关在生产构建中不再有任何效果，玩家即使传入也无法进入测试路径。

## 已知边界

- 双方必须使用完全相同的游戏版本与 DLL；协议或哈希不匹配直接拒绝连接。
- 真实远程（Sakura Frp）双机数据与本机模拟中继数据分别记录，本机回归不能替代远程验收。
- 定点检查不覆盖全部弹幕组合、随机出招与长时间稳定性。
- 测试代码已按编译期隔离：`THOIFNet.csproj` 在未定义 `THOIFNET_TEST` 时 `<Compile Remove="*Test.cs" />`，每个 `*Test.cs` 全文包在 `#if THOIFNET_TEST` 内。生产 DLL 不含测试类型，`--thoifnet-frontendtest` 等测试开关在生产版不存在。仍保留的 `--thoifnet-isolated` / `--thoifnet-smoke` 只用于隔离启动与冒烟截图，不进入玩法测试路径。
- 分发仅含自己的 DLL、公开依赖、说明与第三方许可/对应源码，不含游戏本体、资源、私人存档或反编译结果。
