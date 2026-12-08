# THOIFNet v1.1.0 · 协议 25 原版资源复用

## 正式版

- 主菜单「勇者模式」打开 `CoopLobbyPage`，保留原版图鉴的硬壳、暖米黄纸纹、拍立得和 Back 图案。未入房有「创建房间」「加入房间」「外观设置」，入房后有「联机房间」「外观设置」。Esc 或手柄 B 返回。F8 入口与房间口令已移除。满员拒绝，房主可请离未准备的客机并在本房禁该来源 IP 重连。
- 手账「外观设置」与暂停「设置 → 联机设置」共享三个独立的本机开关。P2 换色默认关闭并支持五种配色，另有 P1 / P2 箭头与人物描边。暂停按钮用仓库内嵌的正常、选中、按下三态手绘贴图。诊断层默认 `DebugOverlay=false`，启用后用 F9 切换。
- 首营地图仪由任一方交互邀请，队友确认后，罗盘在首营就地打开。战后自动回首营重开罗盘，关闭罗盘恢复勇者首营与原勇者槽。主菜单异步预加载手账并缓存页面和贴图；营地加载期间提前准备图鉴，离房重开继续使用有效的手账素材。
- **v1.1.0 · 协议 25 与 v1.0.4 · 协议 24 不兼容，双方需一起升级。**

[当前实现](DESIGN.md) · [实机与性能证据](test-results/1.1.0/verification.json)

## 阶段 0 调研（历史）

2026-12-08 · 调研基线 THOIFNet v1.0.4 / 协议 24 / ee86bf4 · Steam 1.0.91（BuildID 23940636）

**阶段 0 通过，可以进入阶段 1。** 阶段 0 选用电梯面板的外框和双窗底板。v1.1.0 发布包的房间页改用图鉴统计手账底板。隔离单机验证了罗盘在 A999 的原生预加载链上可生成，以及 A999 → 皮丝 → A999 的直接加载和回营控制恢复。首营配对档、双端切换和勇者内存存档保护以源码核查为依据，阶段 4–5 按本文的验收点完成网络实测。

证据来自本机配置和 Addressables、ILSpy 11.2.0.10050 对本机程序集的反编译、仓库代码及隔离 Unity 运行。游戏目录名含 NBSP，通过枚举 Steam 的 `common` 子目录定位。程序集 SHA256 为 `3d75ea6939c9c939a94ca8024fae29ed31d0594e90fb52d4cbe3b3b84824a7bb`，与 [1.0.4 发布记录](test-results/1.0.4/verification.json) 一致。运行只使用正式 Save1–4 的隔离副本，正式四文件持读锁，前后 SHA256 一致。Steam 成就与统计写入在探针中被拦截。

### 1. 列车地图仪与首营注入

| 项目 | 本机配置与实例 |
| --- | --- |
| 交互物 | `CfgInteractableObject[4]`，注释「时空罗盘」。`logicParams`、`interactToken`、`effectName` 为空，`patrolGroupIds=[4]`。 |
| 触发条件 | `CfgInteractPatch` 400、401、402、411–416 的目标为 4，类型为「逻辑参数」，值是 `【打开界面，时空罗盘】`，图标「地图」。这些列车补丁受幕间进度、演出或任务状态控制。`CfgIntermission` 的 2–10 号幕间默认含 4，1 号幕间使用 104。 |
| Prefab | `Assets/AddressableAssets/Mix/InteractableObject/18/时空罗盘.prefab`。104 是 `…/时空罗盘_1.prefab`，使用「不亮的罗盘」，提示为空。 |
| 半径与提示 | Prefab 组件 `InteractableObject.InteractableRangeRadius=2`、`CanInteractInMove=false`。`TipId=6587455`，`CfgText[6587455]` 是「地图仪」/ `Navigation Terminal` / `マップ`。列车和现有营地选择都以水平距离判定，另设 `|Δy|≤20`。 |
| 层级 | 根节点 `InteractableObject`、`AdjustLayer`。直接子节点 `InteractStateSocket` 有 Animator，运行时附加 `AdjustRotate`、`DelayShowSpriteRenderer`。另一个子节点 `Parent` 下有 `EffectSocket`、`InteractTipSocket` 和 `Spine GameObject (留声机)`。 |
| Spine | `NPCSpine` + `Spine.Unity.SkeletonAnimation`，`罗盘拆分_SkeletonData` 内有「不亮的罗盘」「亮的罗盘」「充能」。配置的待机为「亮的罗盘」，移动、准备交互、交互动作数组均为空。Spine 节点下的 `外轮廓` 初始隐藏，含四个 `RenderExistingMesh` 子节点。 |
| 原版落点 | `CfgPatrol` 401，组 4，`设置位置=(33.281,0.169)`。A999 实测右空气墙 `x=8`，商人 3000 约 `x=-3.02`，电梯 4003 约 `x=-9.89`。探针在 `(4,-0.335,0)` 看到仪器正常显示，半径范围右端 `x=6`。阶段 4 在同一首营规则下复核双端落点。 |

**实例化可行。** 在 A999 实际调用 `IntermissionManager.CreateNpc(4)` 后，原版 `Start` 完成，动画和提示 ID 可读，`HaveLogicParams=false`。第二次在 `PreloadInteractableObject(bool isInterMission)` 的 Postfix 包装返回的 `Task`，等待原任务，再调 `CreateNpc(4)`、等待 `InitFinish`、定位并改登记键到 4900；回载实测成功。勇者预先查 `CfgIntermission[99]`，默认列表无 4。其余营地 NPC 由原生补丁后续生成，因此注入完成也要纳入 `CampWork`/就绪门控。

- `CreateNpc(id)` 用 `id` 查配置、实例化并绑定交互 HUD。4900 在本机配置中空闲，原生 `CreateNpc(4900)` 需要它自己的配置行。复用路线保留 Prefab 内部枚举 4，4900 只做 Mod 标识。Prefab 的世界视觉可以在营地运行，原生 HUD 绑定仍依赖常驻的 `动态界面/InteractStateHudRoot`。
- **交互由 Mod 接管。** `HeroCamp.Target` 经过 `HaveLogicParams`，原生 `OnPlayerPositionChanged` 也用内部枚举查字典，且当前主客针对电梯、商人的分支没有罗盘。首营要显式让地图仪参与距离选择，用 4900 发布提示/轮廓并拦截确认，交给 D3 邀请；保留内部枚举 4 时让原生选择器继续跳过该实例，避免用 4 索引已改键的字典。房主的营地扫描和 `InteractableObject.OnEnable` 当前都会送 NPC 给复制层，本地双端生成需排除这一实例。客机 `HeroGuestPreload` 跳过原生 `OnPreload`，由客机营地准备路径补建本地实例，主客用同一坐标。
- **退路。** 若原生 HUD、巡逻补丁或后续场景事件影响完整 Prefab，把 `Parent/Spine GameObject (留声机)` 的视觉分支挂在 Mod 根下，只保留渲染、Spine 数据和「亮的罗盘」循环动画，移除该副本上的原生交互、巡逻与 HUD 绑定。Mod 维护 4900、半径 2、文本 6587455 和邀请动作，复用营地选目标与本地提示的入口；阶段 4 验证创建、清除及双端位置。完整 Prefab 与视觉退路都按同一邀请状态机走。

代码入口见 [HeroCamp.Target 与营地交互](../src/THOIFNet/HeroCamp.cs#L106)、[客机预加载与 CampWork](../src/THOIFNet/HeroRun.cs#L281)、[营地对象复制](../src/THOIFNet/WorldReplication.cs#L345)。

### 2. CoopLobbyPage 原版底板

下表路径均以 `Assets/AddressableAssets/Mix/` 为前缀。挂载点来自游戏运行时的 `UIMgr.界面挂载点`。原版 `获取挂载点和资源路径(PanelEnum)` 用挂载对象名匹配枚举。

| 候选 | 资源和实际层级 | Strip 与改造量 |
| --- | --- | --- |
| 练习和设置 | `PanelEnum.暂停界面` → `UIPanel/23/暂停页面.prefab`。训练部分是 `练习模式界面/背景`（`PausePanel.PracticePageAnim`），含二级界面、Boss 名横幅、阶段列表、Slider、开始按钮、键位提示。另有独立 `PanelEnum.其他设置界面` → `UIPanel/5/其他设置界面.prefab`，内有背景、语言网格、选项网格和确认键。资源目录里也有 `练习模式/练习模式界面*.prefab`，运行中用暂停 Prefab 的子树。 | 可借用按钮、文本和纸纹。实测练习卡位于画面左侧，与右侧暂停菜单分开，阶段列表和二级面板依赖原版 Animator、`PracticeButton`、Toggle 和手工滚动。做双席、端口输入需要重排。 |
| 电梯面板（阶段 1） | `PanelEnum.房间选择界面` → `UIPanel/12/房间选择界面.prefab`。根有 `CanvasGroup / RoomSelected / Animator`，第一层有 `BrightnessMask`、`背景`、`外框`、`扳手`。背景含双窗、关闭按钮、宝石按钮与遮罩。 | 中央底板自带左右对称区域，可给 P1/P2 各一窗。视图 A 沿用同一外框，窗内排建房和加房，最近连接与返回用新控件。先在未激活的 Mod 根下克隆，再 Strip，保留外框、背景、窗框和可重绑的关闭按钮。移除房号字样、场景房间内容、宝石、扳手、无关拦截层，冻结或移除会重写层级状态的 Animator。调用方自己驱动显示。 |
| **图鉴统计（发布包）** | `PanelEnum.图鉴统计界面` → `UIPanel/18/图鉴统计.prefab`。通用层包含活页环、黄纸、页签与书签栏。角色页包含拍立得、标题笔刷、星点虚线、介绍纸与原版文字。 | 房间页沿用原生贴图、键位提示和 Back 图案，由 Mod 驱动两组页签。拍立得改为浅底并保留蓝格纹胶带，入房后左右共用同款相框。纸面正文用图鉴介绍文字的字体，操作按钮沿用 `SoraButton` 与主菜单 `ClickClip`。 |
| DynamicPanel | `GameManager.InitPrucedure` 加载 `Test/1/UI.prefab`，随后初始化其中 `UIMgr/动态界面` 的 `DynamicPanel`。它没有独立 `PanelEnum` 挂载条目。确认框是 `确认框/bg/tipContent` 加「是／否」TransButton，另有警告框、遮罩、教学及 NPC HUD。 | 小型居中提示框适合错误与邀请。整树耦合全局 `ExistFrame`、输入与时间缩放，且可用空间只够短文和按钮。房间页继续调用原版弹窗，模态期间暂停房间页输入，并确保弹窗能在排序值 300 的房间页前显示和接收点击。 |

![阶段 0 隔离实测，左上练习页，右上电梯面板原型，左下原版确认框，右下回载后的 A999 与地图仪](https://raw.githubusercontent.com/Qsualified/THOIFNet/v1.1.0/docs/test-results/native-reuse-1.1.0.jpg)

- **文字与按钮。** 复用原版 `TransText` 的字体、字号参照和 `Outline`，样本 `Boss名字` 使用「荆南麦圆体」65，描边 RGBA 约 `(0.612,0.404,0.204,1)`。正文按房间页空间选字号，`CoopText` 提供文案。使用 `NativeLobbyPage.Bind` 绑定 `SoraButton`，清空原生回调、解除旧 Animator 控制。现有 `Bind` 调 `Down/Click`，合作回调显式播放 `MainMenuPanel.ClickClip` 一次。仅克隆要用的 `KeyTip`，填写有效键位，实测原版练习页的键 0 会在 `KeyTip.Start` 报缺失。
- **文本输入。** 三套观察到的原版候选没有可直接填 IP/端口的控件。使用带细棕边和焦糖橘焦点的 uGUI `InputField`，沿用原版字体。IP/域名按计划限制 ASCII，端口仅数字并在提交时校验范围。保留系统粘贴，输入法组合期间仍在最终提交处校验完整内容；平台支持时将输入法切到关闭，失焦恢复。键盘 Enter 在编辑时结束编辑，Esc 先退出字段，空闲态才提交或返回。
- **焦点。** 保持现有 `NativeLobbyPage.Root` 的 1920×1080 缩放基准。按钮的 `Bind` 不创建手柄焦点图；参考 `EncounterUI/EquipmentUI`，按视图维护明确焦点顺序，接 `InputMgr.HAction/VAction`、`SouthD`、`EastD`，同步鼠标 hover 和字段焦点，避免 `ISubmitHandler` 和原生回调重复提交。打开时隐藏主菜单，原版弹窗优先收输入，退出解绑并还原菜单焦点。手柄方向键可选择最近地址并回填，LT / RT 切页签。新版实机回归检查 1280×720、1920×1080 和 2560×1440 下的三个入房前页签与双席房间。
- **阶段 1 协议。** 当前 `Message.LobbyReady` 已承载 Boss 配装的选择修订、房间修订、Ready 和 Warmed。房间开局准备使用独立 `RoomReady(epoch,bool)` / `RoomState`，避免同名报文的结构和状态机混淆。主菜单的解锁分支同时控制按钮可见性、列表和选中索引，需一起核查；房主解锁校验与可见性使用独立条件。

代码入口见 [NativeLobbyPage](../src/THOIFNet/NativeLobbyPage.cs#L13)、[原生罗盘输入绑定](../src/THOIFNet/EncounterUI.cs#L178)、[配装输入绑定](../src/THOIFNet/EquipmentUI.cs#L149)、[现有 Boss 配装 Ready](../src/THOIFNet/EquipmentLobby.cs#L345)。

### 3. A999 → 普通 Boss → A999

**直达场景加载已实测。** 探针使用普通皮丝 `CfgLevel[1]`（`sceneType=1`，`bossId=皮丝A`，`sceneId=冰屋前的空地A`）。原生 FSM 记录为 `营地 → 1 → -1`，路径依次为 `Assets/AddressableAssets/Scene/4K/正篇关卡/1/冰屋前的空地A.unity` 和 `Assets/AddressableAssets/Scene/营地/营地.unity`。皮丝和玩家实例出现，回载后电梯、商人及地图仪实例出现、营地日间 BGM 重启，恢复操作探针观察到 `State.Normal`、`CanOparte=true`、`CanOpenPause=true`、镜头退出演出。结论覆盖本体皮丝普通关卡的单机往返；其余 Boss 的配置入口一致，网络时序、实际战后/重试、双端镜头和入口回归在阶段 3、5 验收。

| 链路 | 核查结论 |
| --- | --- |
| 原版选关和进战 | `UIMgr` 的「打开界面」事件打开 `CompassPanel`。原版确认经 `GotoTargetTask`（它写 `CurTaskId` 并由 setter 展开任务关卡）、`GotoTargetLevel`、`ChangeScenePrucedure`；`BattleManager.OnActionComplete` 处理剧情、状态和幕间返回。合作继续沿用 `EncounterCatalog.Configure`（根据普通、挑战、练习设置 `CurTaskId/CurTaskLevels/CurLevelIndex`、练习参数、`HeroMode=false`）和 `CoopSession.Reload` 选定的单个 `RowCfgLevel`。现有 8 个 Boss 取普通 Level 1–7、201，挑战 Level 101–107；练习阶段使用对应同一关卡行。 |
| 场景加载与离开旧场景 | `FsmManager.ChangeState<ChangeScenePrucedure>("GamePrucedure", true, row)` 先同步运行旧状态的 `OnExit`。`ChangeScenePrucedure.OnEnter` 清镜头特效与延时、管理池和加载 UI，调用 `SceneManager.ChangeSceneAsync(string scenePath)`。后者按分辨率换路径并走 Addressables `LoadSceneMode.Single`，返回 `Task`。原生流程还重挂 UI Camera、创建空气墙、按 `sceneType=1` 进 `CommonScenePrucedure/BattleManager`，按 `sceneType=2` 进 `IntermissionPrucedure/IntermissionManager`。单调用 `ChangeSceneAsync` 只有换场景能力。 |
| GotoIntermission 参数 | `BattleManager.GotoIntermission(bool battle=false,int delay=0)` 是幕间入口，目标固定 `cfgLevel[-1]`。`delay` 是毫秒，`battle=true` 会等待按钮冷却、可能弹 100205/100206 斗笠提示。非勇者任务 201 且 `First8` 的特例可能回主菜单，`BossMake=true` 的路径会返回 A1。阶段 5 的回营单独发同一 FSM 的 `cfgLevel[-1]`，在新流程的入口按恢复意图设置 `HeroMode=true, BossMake=false`，从而由 `GetScenePath` 解到 A999。 |
| 合作战后 | 当前 `EquipmentLobby.ReturnSelectionFromBattle` 客机发带 `Revision` 的 `PreparationBack`；房主以 `returningFromBattle/CanTeardown/lastPreparedEpoch` 保证单次退出，先广播 `Selecting=true` 再按有序通道 0 发 `Prepare(epoch)`。两端随后 `CoopSession.Leave`，加载 `cfgLevel[-2]` 并等 MainPanel 才还原正式档。就地模式沿用房主裁决、修订/epoch 和先发目标再拆场的顺序，增加返回 A999 的协调路径。Boss 结果、暂停放弃与迟到请求共享这道保护，退回后重开罗盘；关闭罗盘再回勇者操作。 |
| 音频与镜头 | 原生营地 `IntermissionManager.OnExit` 关 BGM，`OnPreload` 以 `HoreModeSettings.GetMusic()` 播放营地日/夜，普通 Boss 由原生战前动作选音乐。退出 Boss 时显式淡出原生战斗 BGM，因为 `BattleManager.OnExit` 只对部分关卡关 BGM；同时 `BattleMusic.Clear` 清旧 epoch 客端源，再让房主广播新场景音乐。客机现有营地分支跳过原版预加载，靠复制音乐状态。回营需清旧的 `ClientSceneLogic/EncounterFlow`、`HeroFixedView`、镜头震动与场景副本，重建自己的跟随目标。房主营地 `CoopCamera` 跟 P1，客机恢复自身营地取景；Boss 阶段继续现有战斗镜头协议。等待双方就绪后再出遮罩和解锁房间页输入。 |

**直达的实际阻碍在现有 Mod 分支。** `StageCompletionPatch` 在 `Hero!=null` 时把正关卡转给 `HeroCamp.StartBattleScene`，后者要求电梯已 `Departing`。同一个补丁对 `-1` 调 `NewVisit`。`NetworkSession.StartRound` 拒绝 `Hero!=null`，现有罗盘和配装的 Tick 又要求 `!CoopSession.Active`，显示逻辑直接隐藏或恢复 `MainMenuPanel`。阶段 3 先按 D4 做显式模式并回归，阶段 5 才用 `BossLobby/BossBattle` 和一次性回营意图跨过这些门，拆出保留房间与 HeroRun 的开战、回营和资源清理。罗盘 Prefab 来自 `UIPanel/19/时空罗盘 1 (1).prefab`，配装来自 `UIPanel/24/符卡配置界面.prefab`，继续挂在现有独立 overlay 根，开关只操作营地 HUD 和输入。

**可落地的遮罩退路。** 若个别 Boss 的原生进场依赖旧幕间回调，在同一房间保持不透明 `LoadingPanel/SceneMask`，先完成源场景 `OnExit`、旧 actor 销毁及资源释放，用新 transition token 调现有 Boss 的预热、`Configure`、`ChangeScenePrucedure`。仅对明确缺失的共同初始化，从 `ChangeScenePrucedure/CommonScenePrucedure` 提取该步骤放在遮罩内，并等远端 `Ready(epoch)` 再揭罩。回程复用下面的重载入口。这个退路把旧场景清理与目标初始化分成两步，玩家全程留在房间。

代码入口见 [Boss 行配置](../src/THOIFNet/EncounterCatalog.cs#L79)、[合作场景进出](../src/THOIFNet/CoopSession.cs#L125)、[选关返回](../src/THOIFNet/EquipmentLobby.cs#L138)、[Teardown 与 SceneReady](../src/THOIFNet/NetworkSession.cs#L1478)、[音频复制](../src/THOIFNet/BattleMusic.cs#L47)、[CoopCamera](../src/THOIFNet/ClientPresentation.cs#L197)。

### 4. 首营 Open、RestoreCamp 与换绑

#### 4.1 配对档保留同一局

- `BeginHero → CoopSession.Begin(hero:true) → HeroRun.Initialize → HeroPairSession.Open`。房主调用 `Store.Begin`，同一 `Run` 和 `Authority` 提交进 `Open`，客机采纳房主基线，两端恢复个人持久数据和营地进度。首次电梯出发前是 `Phase="camp", Level=-1, Attempt="", Ending=null, Rewards=null`，两人的分数历史为空。教学、商店等首营合法进展可能已更新配对档，因此邀请获准时保存**当前**基线、`Head/Revision`，不能用刚开局的对象值替代。
- 远征期间挂起 `HeroCamp.Tick`、`CaptureHero`、`SyncGuestTeaching`、`Trade/SavePurchase` 与奖励/终局路径，Boss 回合及回营都保持该 `Open` 与配对档链头。当前网络 Tick 会尝试捕获营地教学等变化，仅保留 `Hero` 引用会触发这条支路。远征结束再恢复捕获，避开把载入初始化写成进度。
- 真正断线或离房走原来的房主结算与耐久同步，使用保留的勇者数据和 `Store.Finish(open.Run)`。首营空局记 `abandon`，无战斗失败记录，空历史按原分数计算，`NativeVictory` 延用上一局；`end/<Run>` 提交一次并关闭 `Open`，审计带阶段、epoch 和退出原因。断线尚未核对时沿用配对档 `Pending` 的恢复流程。

来源：[HeroPairSession.Open/Capture](../src/THOIFNet/HeroPairSession.cs#L342)、[SettlementBasis 与 Finish](../src/THOIFNet/HeroPairStore.cs#L92)、[离房结算入口](../src/THOIFNet/Plugin.cs#L840)、[既有双端配对档验证](test-results/hero-pair/verification.json)。

#### 4.2 RestoreCamp 条件与恢复次序

1. 入口仅接受当前房间与 epoch 的首营远征返回。进入远征时要满足 `run.Level==-1`、`CampEntered`、`Visit==1`、`Shared.Out.Count==0`、`Phase==Free`，双方已就绪且无遮挡、无待处理交互。检查实际活动场景为 A999 的「营地」和配对档 `Open.Phase=="camp"`。营地 `Cycle` 可因取消选关而大于 1，所以保留现场值。原版 `FirstCampsite` 在 `GetScenePath` 中会把 1 消耗为 0，不能做首营的唯一判据。营地补丁「初始营地」也有 `Out.Count==0` 的原生判断。
2. 用恢复意图截住 `StageCompletionPatch` 的 `-1` 常规分支，阻止 `NewVisit`、勇者战后 `CaptureHero(phase:"camp")` 以及普通 `HeroScene` 再触发清理。保留 `Visit/Cycle`，只更新场景代次和网络 epoch；在两边按恢复语义接收状态，避免 `CampState` 因 visit/cycle 差异调用 `Trade.NewVisit`。重新建立场景对象引用，清旧电梯、目标父节点缓存、提示与临时输入，恢复双方个人装备和状态。进入时没有待执行交易，恢复时也无需重开交易。
3. **引导有原生和 Mod 两层。** 原生 `PreloadInteractableObject` 在 HeroMode 下用 `CurSave4Data.Dic` 中「勇者模式演出AA」缺失且 `Out.Count==0` 选 `660101`，其 660112 写 AA、660113 保存、660114 放行。其他分支还可选 B/C/D/E、香薰与铃仙提示。即使 AA 已存在，空历史会走 `184560001`，它移动玩家和镜头、播放「电梯首次入场」、然后才放行。正式恢复应在该次营地预加载安排的单次开场派发处换成恢复动作，并保留已有 AA、弹窗和配对档标记。探针在返回时只跳过营地开场派发，同时手动放置角色、解除遮罩、调用 `Player.Free` 恢复控制；`HeroCamp.IntroSeen` 是战斗入场标志，按计划在恢复时置 true 仅提供 Mod 侧保护。
4. 完成原版入营和营地补丁、`CampWork`、新地图仪绑定、两端 Ready 后再放行。复原电梯的静止可交互状态，核对 `HeroModePerformance.P/Performance` 和碰撞层；在地图仪两侧用固定位置重建双方 actor 并恢复个人镜头与提示。罗盘打开期间仍由 BossLobby 阻挡营地操作。验收需关闭罗盘后实际使用电梯和商人；探针已验证玩家、镜头和交互物可重建。

对应代码见 [StageCompletionPatch](../src/THOIFNet/CoopSession.cs#L711)、[NewVisit/目标查找](../src/THOIFNet/HeroCamp.cs#L96)、[客机 CampState 应用](../src/THOIFNet/HeroCamp.cs#L580)、[原版首营证据](HERO-MODE-FLOW.md)、[双端首营观测](test-results/hero-camp/verification.json)。

#### 4.3 Save1–4 图和切换保护点

| 容器 | 绑定入口 | 核对的关键内容 |
| --- | --- | --- |
| Save1 | `SaveManager.Save1.Save1Datas` 与 `CurSave1Data` | 槽号勇者 4、Boss 3。勇者两位 owner 的 `Slot.Data`，历史 `Out`、任务、`CoinInner/CoinInner1/CoinTotal/CoinOut/CoinOut1`、背包和装备引用。同步 `Player.Data` 与已初始化的 `FuKaDaoJuPanel.m_Instance.Data`，Boss 轮用独立 `Template` 和各自配装数据。 |
| Save2 | `SaveManager.Save2.Save2Datas`、`CurSave2Data`、`Save2.CurIndex/Old/SettingData` | 同时绑定 `SaveManager.SettingData`、`OldIndex`、`GameManager.StatisticsMgr`。临时槽的统计、剧情历史与设置图归 Boss，设置用独立副本（沿用 HeroRun 的复制方法，保留 Current/Default 关系和 `m_Dic`）。 |
| Save3 | `SaveManager.Save3.Save3Datas` 与 `CurSave3Data` | `UniqueIDIndex`、辅助模式、教程、`IntermissionTcs`、`OldPatchIds`、`CurCantRepeatPatchIDs`。Boss 配装和原版流程只使用 Boss 容器。 |
| Save4 | `SaveManager.Save4.Save4Datas` 与 `CurSave4Data` | 原生演出和补丁 `Dic`，保留 AA、解锁香薰等勇者记录。原生 `LoadPlayerData(false, only4:true)` 会从磁盘重建 `Save4` 和当前槽，已存在的 `HeroLoadGuard` 保护这条读档路径。 |

- `HeroSaveBindings` 已覆盖外层四对象、当前四指针及设置/统计/索引，`HeroRun.owners[0/1]` 各有一图。扩展复用它，`SetCurSaveData(3)` 仅作用于新建且自洽的 Boss 图。当前旧 Boss 的 `Begin` 只创建四个 `CurSave*Data`，而原生 `SetCurSaveData` 会走外层列表，因此阶段 5 补齐外层快照。正式档 `originalSaves` 和 `HeroRun.original` 仍由最终离房持有。
- 源场景退出和 actor `OnDestroy` 仍可能读写所属绑定。特别是 `BattleManager.OnExit` 写当前 Save1 的 `SaveVision`，营地 `OnExit` 读当前幕间。探针把交接放在 `FsmBase` 调完旧 `OnExit` 后的 `ChangeScenePrucedure.OnEnter` 前缀，按 4→3→4 切换成功。正式实现还需在交接前清理旧 actor/延迟回调，或让剩余销毁回调在原 owner 作用域结束后放回目标绑定。Boss 资源释放沿用原返回顺序，旧场景停止报告 `CombatTips` 后再释放对应 Addressables。断线与返回共用一次性转换，完整离房才放开正式档。
- `SessionSaveGuard` 以 `CoopSession.Active` 屏蔽 `SavePlayerData`，切换全程保持 Active。进一步保留 `HeroLoadGuard` 的隔离作用和原有成就/统计写入门。除此之外，挂起原生进度及盘外经济回调。即使禁止写盘，回营 `OnPreload/OnEnter` 仍会动 `商人开关`、`PosAndID`、`Battle`、`ShieldId`、`Progress`、音乐标记及补丁/教学列表；回载用恢复专用工作数据，或在原生初始化后恢复这些持久字段并保留场景对象。商人随机与音乐选择以出发前首营状态恢复，避免回载重抽。涉及记忆状态的 `gm.HeroMode/BossMake/PracticeMode/Challenge`、任务/练习索引、`FirstCampsite/HeroTip/勇者模式返回`、`Player.FirstHero/m_FirstHeroMode` 和 `QTimes/ETimes` 随各阶段恢复。
- 阶段 5 在挂起前、每次 Boss→A999、回勇者操作后，对双方勇者内存槽做同一种序列化指纹，并额外断言币、统计对象、装备列表及装备对象引用。只读锁及磁盘 SHA 验证正式档，另比对配对档 `Open` 和 `Head`。本轮探针验证正式文件 SHA 一致与回载时 `CurSave4Data` 引用命中原槽；完整内存图指纹属于阶段 5 的硬验收。

代码入口见 [HeroSaveBindings 与 owner 图](../src/THOIFNet/HeroRun.cs#L12)、[HeroLoadGuard](../src/THOIFNet/HeroRun.cs#L229)、[SessionSaveGuard](../src/THOIFNet/CoopSession.cs#L708)、[原有 CoopSession 清理顺序](../src/THOIFNet/CoopSession.cs#L431)。

### 阶段 0 验收与当时计划

| 阶段 | 验收 |
| --- | --- |
| 0 | 地图仪确定到配置行和 Prefab，首营实例化与移位实测。三底板完成结构与截图比对。直达普通皮丝与重载 A999 单机实测。配对档、原生引导和四容器换绑有明确代码证据。 |
| 1 | 使用电梯底板，走建房／加房／准备；验证房主解锁、客机可见、返回和错误提示，完成手柄实测与三档分辨率。 |
| 3 | 先回归原勇者全流程和旧 8 位 Boss 入口。显式模式下断言 Boss 阶段不会执行勇者交互、捕获与结算。 |
| 4–5 | 两端本地地图仪、邀请互斥、8 个 Boss、至少连续往返 5 次、胜败重试、罗盘关闭后电梯和商人、覆盖层/加载/战斗断线、音画恢复、两类 SHA 与配对档审计。 |

隔离探针观察到本版原生菜单缺图（`解锁强度点.png`）、练习 `KeyTip` 键 0，以及换场时 Unity 清除已失效的 Camera Overlay；它们保留在观测结论中。阶段 0 的直达验证用受控场景与入口，尚未执行 v1.1.0 的双端协议、同步战后及完整存档验收。本次仅留下此文档和截图证据。
