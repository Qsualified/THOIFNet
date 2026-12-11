# THOIFNet v1.2.0 性能优化升级计划书

> 编制日期：2026-12-09（香港时间，UTC+8）
> 基线版本：v1.1.0 · 协议 25 · 提交 `9bdba91`（文中源码行号均以此提交为准）
> 目标版本：v1.2.0 · 协议 26
> 目标游戏：Steam 1.0.91 / BuildID 23940636（不变）
> 文档性质：计划书。文中所有收益均为**待实测的预期**，不作为已达成成绩引用。

---

## 1. 版本定位

v1.2.0 直接接续 v1.1.0，跳过 1.1.x，是一个**以性能与稳定性为主的版本**。本版本：

1. **先补正确性缺口**：修复营地任务、装备预热、Boss 回营和安装器四处异常路径缺陷（F01–F04）。其中三处与本轮要改的加载、预热、回营代码位于同一路径，必须先修。
2. **消除可感知的卡顿与分配**：以“操作→双方可用”时间、帧耗时 P95/P99/最大单帧、托管分配量为准，处理离房同步等待、切景分配、房主弹幕热路径、资源缓存失效和 UI 重建。
3. **允许协议升级到 26**：对话差量同步、HUD 静态信息按版本发送等需要改线格式的优化一并完成。
4. **建立可复现的性能基线与 CI**：每项性能结论都有同构建、同 DLL 指纹的前后对照。

### 1.1 目标

| 编号 | 目标 | 衡量方式 |
|---|---|---|
| G1 | 四处异常路径具备明确、可恢复或安全失败的收尾 | 故障注入回归全部通过，正式存档前后 SHA-256 一致 |
| G2 | 离房／结算不再出现由同步等待造成的长帧 | 离房、结算期间主线程最长单帧显著低于基线（目标 ≤ 50 ms，以实测确认） |
| G3 | 切景、同场重试、罗盘↔配装的“操作→双方可用”时间与尖峰下降 | P50/P95 与最大单帧对比 v1.1.0 同条件基线 |
| G4 | 高弹幕密度下房主帧耗时与 GC 分配下降 | 房主 P95/P99 帧耗时、每秒托管分配量、GC 次数 |
| G5 | 对话与 HUD 同步的带宽、可靠通道积压下降 | 每秒字节数、可靠包数、可靠通道积压峰值 |
| G6 | 出电梯帧尖峰获得可归因的测量数据 | 给出根因结论或排除清单 |
| G7 | 仓库具备不依赖原版程序集的轻量 CI | PR 自动运行纯 .NET 断言与 Python 测试 |

### 1.2 非目标

- **不追求“整体提速 N 倍”或“删除一半代码”**。源码分析只能证明局部卡顿与分配的优化空间，无法支撑整体倍数级提速；生产代码也没有可等价删除一半的部分。
- **不扩展客机预测范围**（垂直方向预测，C06）。普通长按起跳的影子预测仍有误差超限，属于功能性改动，后续单独验证。
- **不重写核心架构**：房主权威模拟、客机视觉复制＋局部预测、`ActorContexts` 上下文切换保持不变。
- **不删除测试、文档、同步屏障或存档保护**以换取行数或速度。
- **不改变原版演出、3 秒准备倒计时、15 秒复活时序、持久化／确认屏障**。
- **不改变信任模型**：仍是面向可信好友的双人联机 Mod，不增加公开大厅或身份认证。

---

## 2. 兼容性与发布约束

| 项目 | 约束 |
|---|---|
| 协议版本 | 升至 **26**。线格式变更仅限 C02、C03、C04 三项；其他条目不得顺带改协议 |
| 联机兼容 | 连接密钥 `Protocol.Key(Version, game, mod)` 包含协议号与 Mod DLL 指纹（[NetworkSession.cs:369–375](../src/THOIFNet/NetworkSession.cs#L369-L375)），1.2.0 与 1.1.0 及更早版本互相拒绝，双方须同步升级 |
| 存档 | 不改正式存档、临时 Boss 存档与配对档格式；历史配对档夹具必须可被 1.2.0 读回并延续提交链 |
| 构建 | 生产／测试构建隔离、零警告零错误、生产 DLL 0 个测试类型、依赖锁定与打包溯源不变 |
| 程序集版本 | `AssemblyVersion=1.2.0.0` |

---

## 3. 范围总览

本计划共 50 个条目，编号规则：F＝缺陷修复与工程，A＝加载／切景／退出，B＝帧耗时／内存／渲染，C＝网络与操作反馈，D＝代码精简。

| 处置 | 数量 | 条目 |
|---|---:|---|
| 正确性修复（必做） | 4 | F01、F02、F03、F04 |
| 工程（必做） | 1 | F05（CI） |
| 核心性能（高优先） | 21 | A01、A03、A04、A05、A06、A09、A10、A11、A12、A13、A14、B01、B02、B03、B04、B05、C01、C02、C03、C04、C05 |
| 随同优化（低风险） | 15 | A02、A07、A15、A17、A18、B06、B07、B08、B09、B10、B11、B12、B13、B16、B17 |
| 代码精简 | 3 | D02、D03、D04 |
| 视进度纳入 | 3 | A08、A16、B15（仅“描边按需预热”部分） |
| 推迟到后续版本 | 3 | C06（垂直预测）、B14（描边渲染重做）、D01（LiteNetLib 覆盖文件改造，放到 1.2.x） |

> [!NOTE]
> A13／A14 改的是离房、结算时的同步等待，与 F03 的回营收尾在同一组协程上；A05／A06 改的是装备预热的串行与缓存，与 F02 的预热收尾在同一函数上。两组都按“先修正确性、再改性能”的顺序在同一工作包内完成。

---

## 4. 工作包

工作包按依赖顺序排列。每个条目独立提交，提交信息带条目编号；高优先条目需附同构建前后测量。

### WP0 · 基线与测量工具（前置）

| 任务 | 内容 |
|---|---|
| 0.1 冻结基线 | 以 v1.1.0 测试 DLL 为基线，同机、同档、同配置采集以下场景各 ≥ 5 轮：冷／热启动、首次打开房间页、进入首营、罗盘↔配装往返 10 次、Boss 进出、同场重试、首次打开暂停设置、离房、勇者结算、高密度弹幕 Boss 战 |
| 0.2 指标 | 主客双方：“操作→双方可用”时间；帧耗时 P50/P95/P99、最大单帧、>16.7 ms／>33 ms 帧数；每秒托管分配量与 GC 次数；常驻内存；客机实体数、创建／销毁耗时；各通道每秒字节数与可靠通道积压 |
| 0.3 扩展诊断 | 在 `Performance.cs` 增加分配计数（`GC.GetAllocatedBytesForCurrentThread` 差分）、切景／离房／结算分段计时；仅测试构建或诊断开关启用，不给生产热路径增加成本 |
| 0.4 电梯尖峰 | 现状：出电梯前后帧时间存在尖峰，但电梯动画结束回调本身不足 1 ms；Windows Performance Recorder 原生采样曾以 `0xc5585011` 失败。本版本再尝试原生采样，不可用时改用分段 `Stopwatch` 覆盖出电梯前后 ±60 帧的 Update、LateUpdate、资源加载回调与 GC 事件，输出根因或排除清单。**不以修复该尖峰为发布条件** |
| 0.5 证据格式 | 新建 `docs/test-results/1.2.0/`，`build.json`／`verification.json` 沿用现有格式，每条记录绑定测试 DLL SHA-256 |

**出口条件**：基线落盘；记录同场景重复测量的离散度，作为判断后续改善是否显著的依据。

### WP1 · 正确性修复（F01–F04）

| 条目 | 问题 | 改法 | 验证 |
|---|---|---|---|
| **F01** 营地异步任务错误被覆盖 · [HeroRun.cs:492–498](../src/THOIFNet/HeroRun.cs#L492-L498) | `HeroCampLoading.Postfix()` 以 `IsCompleted` 判断是否替换旧任务；该属性对成功、失败、取消均为真，已失败／取消的旧任务会被后续任务直接替换，最终等待观察不到错误 | 仅当旧任务 `IsCompletedSuccessfully` 时替换；失败／取消任务保留进 `WhenAll`；已成功任务不累积 | 纯 .NET 断言：失败＋后续成功、取消＋后续成功、成功＋后续成功三种组合下最终状态正确 |
| **F02** 装备预热异常锁死准备 · [EquipmentLobby.cs:283–294](../src/THOIFNet/EquipmentLobby.cs#L283-L294) | `Warm()` 开头置 `warming=true`，迭代器释放与复位在循环之后；预热中抛异常时不执行，`EnsureWarm()` 的 `!warming` 永不满足，双方已准备却无法开战 | 手动驱动迭代器＋`try/finally` 统一收尾：总是释放迭代器、复位 `warming`；失败不标记为预热成功；提示玩家并允许重新准备；嵌套资源协程纳入同一边界 | 测试构建故障注入：预热中抛异常 → 状态复位、可再次预热、不会误开战 |
| **F03** Boss 回营失败卡在过渡态 · [CoopSession.cs:107–172](../src/THOIFNet/CoopSession.cs#L107-L172)、[EquipmentLobby.cs:155–173](../src/THOIFNet/EquipmentLobby.cs#L155-L173)、[NetworkSession.cs:1549–1564](../src/THOIFNet/NetworkSession.cs#L1549-L1564) | `ReturnBossToCamp()` 先置 `RestoringCamp`、`Starting`，45 秒超时、异步加载失败或存档一致性检查异常都会让协程提前结束而不清除标志；房主、客机入口直接 `yield return` 嵌套协程，无异常边界；后续离房也会被阻塞 | 参照离房流程（[Plugin.cs:900–956](../src/THOIFNet/Plugin.cs#L900-L956)），入口改为手动驱动协程并捕获异常，统一进入 `RequireRestart()` 安全失败态并保护存档引用。**不得**简单置假标志后恢复游戏，因为场景或临时存档可能不完整 | 故障注入：超时、加载失败、`CheckBindings` 失败三类 → 进入安全失败、不写正式档、正式 Save1–4 哈希不变、离房不被阻塞 |
| **F04** 安装器接受残缺加载环境 · [Install.ps1:147–160](../scripts/Install.ps1#L147-L160) | 已有 BepInEx 5 核心文件但 Doorstop 启动代理 `winhttp.dll` 缺失时，安装器仍报告成功，Mod 实际不会加载 | 检测是否存在其他可识别的有效加载方式；无法确认时明确提示并中止，或经用户确认后补齐随包 Doorstop；不静默覆盖第三方加载器 | `Test-Package.ps1` 新增“缺失 winhttp.dll”用例 |

**出口条件**：四项均有自动化或故障注入回归；双构建零警告；断言数增加并记录。

### WP2 · 离房与结算卡顿（A13、A14）

| 条目 | 问题 | 改法 | 功能边界 |
|---|---|---|---|
| **A13** · [NetworkSession.cs:1582–1586](../src/THOIFNet/NetworkSession.cs#L1582-L1586)、[Performance.cs:178–203](../src/THOIFNet/Performance.cs#L178-L203)、[Performance.cs:258–265](../src/THOIFNet/Performance.cs#L258-L265) | 性能报告已在后台生成，但会话 `Dispose` 用 `WaitOne` 同步等待队列写完 | 冻结纯数据快照交给全局后台队列，游戏退出时统一收尾 | 保留成功／失败通知；进程退出前必须写完 |
| **A14** · [NetworkSession.cs:566–617](../src/THOIFNet/NetworkSession.cs#L566-L617)、[HeroPairSession.cs:94–98](../src/THOIFNet/HeroPairSession.cs#L94-L98)、[HeroPairSession.cs:410–421](../src/THOIFNet/HeroPairSession.cs#L410-L421) | 离房／结算路径调用 `FlushWrites` 后 `GetResult()`，主线程同步等待存档后台任务 | 改为退出协程中轮询等待，期间画面与网络继续处理 | 必须等本机落盘才算完成；保留 ACK 等待上限及“对端未确认时本地保存、下次补齐”行为。改善的是响应性，不是磁盘速度 |

与 F03 共用协程驱动方式和异常处理。
**验收**：离房、勇者结算各 ≥ 10 次，主线程最长单帧对比基线；正式存档前后 SHA-256 一致；配对档提交链连续。

### WP3 · 房主弹幕热路径（B01–B05、C01）

| 条目 | 问题 | 改法 | 功能边界 |
|---|---|---|---|
| **B01** · [WorldReplication.cs:1007–1064](../src/THOIFNet/WorldReplication.cs#L1007-L1064) | 池化弹幕每次出生都重建 Entity、VisualNode 和多个数组，回收只移除登记 | 按预制体缓存布局，回收时保留元数据以复用 | 每次出生仍分配**新网络 ID**，刷新基线与全部运行状态 |
| **B02** · [BattleVisuals.cs:82–92](../src/THOIFNet/BattleVisuals.cs#L82-L92) | `BindRuntime` 每次出生遍历 Transform；`runtimeIds` 无条件 Add，同实例 ID 重复累积到整轮清理 | 缓存绑定路径；同实例同代次只登记一次 | 销毁、重挂、换场时缓存失效 |
| **B03** · [WorldReplication.cs:74–79](../src/THOIFNet/WorldReplication.cs#L74-L79)、[SceneEnvironment.cs:88–90](../src/THOIFNet/SceneEnvironment.cs#L88-L90) | 同一骨骼数据每个实例都新建动画名数组和字典 | 按 `SkeletonData` 共享只读动画索引；非骨骼共享空表 | 可变播放状态仍各自独立 |
| **B04** · [WorldReplication.cs:333–389](../src/THOIFNet/WorldReplication.cs#L333-L389)、[WorldReplication.cs:1112–1133](../src/THOIFNet/WorldReplication.cs#L1112-L1133)、[WorldReplication.cs:1188–1202](../src/THOIFNet/WorldReplication.cs#L1188-L1202) | 关键、普通、光束三条同步流各扫一遍全体实体，普通流还复制列表 | 按类型／附着状态建索引，出生回收时维护 | 保留 60/20 Hz 调度、轮转公平性与包大小预算 |
| **B05** · [WorldReplication.cs:1074–1098](../src/THOIFNet/WorldReplication.cs#L1074-L1098)、[WorldReplication.cs:1137–1155](../src/THOIFNet/WorldReplication.cs#L1137-L1155) | 隐藏节点先采完位置、颜色、材质、动画全部状态才判断跳过 | 先读 active、粒子与贴图变化，稳定隐藏时跳过其余采样 | 激活当帧完整同步；保留周期刷新与拖尾规则 |
| **C01** · [NetworkSession.cs:178–205](../src/THOIFNet/NetworkSession.cs#L178-L205)、[ReliableChannel.cs:125–145](../src/LiteNetLib.Unity/Overrides/ReliableChannel.cs#L125-L145) | 每帧统计与普通快照预算只需队列数量，却对 5 个通道加锁遍历可靠窗口并计算最老时间 | 增加轻量在途／排队计数；详细年龄维持低频采样 | 保持线程一致性，不得漏计在途包；同步更新覆盖文件的溯源记录 |

> [!IMPORTANT]
> B01／B02 涉及池化对象复用，最容易引入“旧状态混入新弹幕”。测试构建内保留 A/B 开关，在同一 DLL 内对照，验证客机实体注册键匹配、关键 16／普通 8 槽姿态历史零错配、无残留粒子与拖尾。

**验收**：选弹幕最密的 2 个 Boss 与 1 个勇者关，房主 P95/P99 帧耗时、每秒分配量、GC 次数对比基线；客机无丢弹、无漏特效。

### WP4 · 加载、切景与资源缓存（A04–A07、A09–A12）

| 条目 | 问题 | 改法 | 功能边界 |
|---|---|---|---|
| **A10** · [SceneEnvironment.cs:81–101](../src/THOIFNet/SceneEnvironment.cs#L81-L101)、[SceneEnvironment.cs:317–337](../src/THOIFNet/SceneEnvironment.cs#L317-L337) | 切景时主客两端为每个 renderer 都分配姿态／贴图历史与收发数组，其中一半只有对方用得到 | 按主机／客机及 renderer 类型分别分配 | 两端节点编号保持一致 |
| **A11** · [WorldReplication.cs:1789–1839](../src/THOIFNet/WorldReplication.cs#L1789-L1839)、[WorldReplication.cs:1216–1275](../src/THOIFNet/WorldReplication.cs#L1216-L1275) | 同场重试只保留模板，视觉副本实例池仍全部销毁 | 保留能彻底重置的闲置实例，受原池预算约束 | 新一轮清除网络 ID、姿态、粒子、拖尾、回调绑定 |
| **A12** · [WorldReplication.cs:395–432](../src/THOIFNet/WorldReplication.cs#L395-L432)、[WorldReplication.cs:1308–1375](../src/THOIFNet/WorldReplication.cs#L1308-L1375)、[ReplicaPoolBudget.cs:139–146](../src/THOIFNet/ReplicaPoolBudget.cs#L139-L146) | 2 ms 创建预算拦不住单个大任务（一次 Instantiate／清理／绑定完整执行）；销毁仅按每批 24 个限制，不受时间预算 | 按已有耗时记录提前建重型模板；可拆步骤分帧；销毁改按时间／节点预算调度 | 保留内存上限；尾帧成本另测 |
| **A09** · [HeroFixedView.cs:142–150](../src/THOIFNet/HeroFixedView.cs#L142-L150)、[HeroFixedView.cs:366–377](../src/THOIFNet/HeroFixedView.cs#L366-L377)、[EquipmentRuntime.cs:19–39](../src/THOIFNet/EquipmentRuntime.cs#L19-L39) | 勇者战斗采样检查“决着／完美决着”演出时调用 `WaitForCompletion`，冷缓存会卡主线程；同时反复 `Find` | 关卡开始时异步预热两种演出，或登记实际演出实例；减少 `Find` | 两种胜利演出完整保留 |
| **A05** · [EquipmentLobby.cs:263–340](../src/THOIFNet/EquipmentLobby.cs#L263-L340)、[EquipmentRuntime.cs:41–54](../src/THOIFNet/EquipmentRuntime.cs#L41-L54) | 完整装备预热把 19 项通用资源、弹幕、宣言及装备依赖逐项串行等待 | 独立资源并行启动，按确定顺序登记；已确定的装备资源提前预读 | 仍须双方资源齐备才开战（依赖 F02） |
| **A06** · [EquipmentLobby.cs:102–107](../src/THOIFNet/EquipmentLobby.cs#L102-L107)、[EquipmentRuntime.cs:56–60](../src/THOIFNet/EquipmentRuntime.cs#L56-L60) | 基础预热缓存键含房间 Revision，完整预热还清空资源注册；换任一装备，未变化的资源也一起失效 | 资源身份与房间确认版本分离，只增删差集；缓存设内存上限 | 保留版本校验 |
| **A07** · [EquipmentLobby.cs:322–340](../src/THOIFNet/EquipmentLobby.cs#L322-L340) | 每次配装都新建全 Buff 字典、拼接效果字符串并多次正则匹配 | 按游戏版本缓存 Buff→资源依赖图，配装时只合并集合 | 保留递归 Buff、奖励资源与稳定登记顺序 |
| **A04** · [EncounterUI.cs:42–85](../src/THOIFNet/EncounterUI.cs#L42-L85)、[EncounterUI.cs:144–166](../src/THOIFNet/EncounterUI.cs#L144-L166)、[EquipmentUI.cs:35–86](../src/THOIFNet/EquipmentUI.cs#L35-L86) | 罗盘↔配装切换时反复销毁并克隆整页；切 Boss 还销毁重建阶段按钮 | 按会话缓存页面，小池复用按钮，只更新数据 | 重置焦点、事件、拖拽与异步代次；持有资源句柄，防止换场后原版缓存释放导致贴图失效（白底） |

**验收**：首营进入、Boss 进出、同场重试 ×5、罗盘↔配装往返 ×10、换装备 ×20，分别记录“操作→双方可用”与最大单帧；常驻内存不超过基线＋预设上限；重试后无旧状态残留。

### WP5 · UI 与启动（A01、A03、A15、A17、B08–B10）

| 条目 | 问题 | 改法 |
|---|---|---|
| **A01** · [Plugin.cs:138–188](../src/THOIFNet/Plugin.cs#L138-L188) | 启动补丁除 ActorMethodPatch 外均整类执行完才检查 9 ms 帧预算，大类可能卡住一整帧 | 对实测耗时大的类按目标方法分片，共享扫描结果；响应性与总启动时间分别记录 |
| **A03** · [CoopLobbyPage.cs:197–255](../src/THOIFNet/CoopLobbyPage.cs#L197-L255)、[CoopLobbyArt.cs:32–157](../src/THOIFNet/CoopLobbyArt.cs#L32-L157) | 房间页预热时三次同步 GPU 回读（`ReadPixels` 会等待 GPU）、逐像素处理、四页构建连续完成；首次切色板也同步重染 | 改 `AsyncGPUReadback`，纯像素处理放后台，四页 UI 主线程分批构建；保留页面缓存与原外观。异步回读会多出若干帧完成延迟，验收同时比较卡顿、可用时间与内存 |
| **A15** · [CoopPauseMenu.cs:32–57](../src/THOIFNet/CoopPauseMenu.cs#L32-L57)、[CoopPauseMenu.cs:132–143](../src/THOIFNet/CoopPauseMenu.cs#L132-L143) | 首次打开暂停设置时现场解码 PNG、构建控件 | 在加载／空闲阶段准备，仅针对首次，避免无条件增加启动负担 |
| **A17** · [WorldReplication.cs:777–795](../src/THOIFNet/WorldReplication.cs#L777-L795)、[HeroFixedView.cs:190–202](../src/THOIFNet/HeroFixedView.cs#L190-L202)、[SceneEnvironment.cs:425–432](../src/THOIFNet/SceneEnvironment.cs#L425-L432) | Hazard、内嵌对话图、缺失 Sprite 未命中缓存时各自做全局对象扫描（Sprite 扫描已有每秒节流） | 资源加载／场景注册时建索引，Sprite 按名称＋纹理区分；保留迟到资源的有限兜底 |
| **B08** · [CoopLobbyPage.cs:529–678](../src/THOIFNet/CoopLobbyPage.cs#L529-L678) | 房间页每帧重算整页文本与状态 | 按连接、准备、倒计时秒数、Ping、页签、语言变化刷新；输入与模态检查保持每帧 |
| **B09** · [BattleHud.cs:335–358](../src/THOIFNet/BattleHud.cs#L335-L358)、[BattleHud.cs:397–457](../src/THOIFNet/BattleHud.cs#L397-L457)、[Plugin.cs:1102–1125](../src/THOIFNet/Plugin.cs#L1102-L1125) | HUD 与队友血条重复格式化、查组件、写未变值 | 缓存组件，只在血量、冷却整数、金币等变化时更新；本人原生血条与 Boss 战队友条均保留 |
| **B10** · [HeroDialogueView.cs:122–132](../src/THOIFNet/HeroDialogueView.cs#L122-L132)、[HeroDialogueView.cs:154–228](../src/THOIFNet/HeroDialogueView.cs#L154-L228) | 客机对话反复查 CanvasGroup、写未变布局 | 缓存子节点、Graphic、CanvasGroup，只写变化属性；换气泡／教学／结构变化时重建缓存；保留淡入与移动动画 |

### WP6 · 协议 26 网络优化（C02–C05）

| 条目 | 问题 | 改法 | 功能边界 |
|---|---|---|---|
| **C02** · [HeroFixedView.cs:119–178](../src/THOIFNet/HeroFixedView.cs#L119-L178)、[HeroDialogueView.cs:73–85](../src/THOIFNet/HeroDialogueView.cs#L73-L85)、[HeroDialogueView.cs:134–152](../src/THOIFNet/HeroDialogueView.cs#L134-L152) | 对话每 65 ms 完整递归、序列化整棵 UI 树后才比较是否变化 | 缓存布局与组件，按节点和属性记录变化，只构造并发送差量；进入新对话、气泡或教学时发送完整基线 | 保留文字、表情及全部显示状态；丢包／重连后可凭基线恢复 |
| **C03** · [HeroFixedView.cs:164–187](../src/THOIFNet/HeroFixedView.cs#L164-L187)、[Protocol.cs:50–59](../src/THOIFNet/Protocol.cs#L50-L59) | 对话子节点的动画变化也重发完整可靠控制包；现有 motion 流只覆盖顶层 | 子节点连续姿态并入带布局版本号的非可靠 motion 流；可靠流只承载结构、文字、教学和控制 | 保留最终状态恢复与丢包处理；布局版本不匹配时丢弃旧 motion |
| **C04** · [BattleHud.cs:122–164](../src/THOIFNet/BattleHud.cs#L122-L164)、[LaserTest.cs:22](../src/THOIFNet/LaserTest.cs#L22)、[HeroExperienceTest.cs:169](../src/THOIFNet/HeroExperienceTest.cs#L169) | HUD 动态数值包每次顺带重发 Boss 名称、头像、阶段图标等静态字符串；包内双人位置字段只被测试读取 | 静态信息按版本号单独可靠发送，连续数值保持原频率与独立解码；双人位置移出生产包（约省 24 字节／包），测试改从测试专用通道读取 | 协议、校验与全部相关测试一起调整 |
| **C05** · [NetworkSession.cs:1317](../src/THOIFNet/NetworkSession.cs#L1317)、[ClientPrediction.cs:94–146](../src/THOIFNet/ClientPrediction.cs#L94-L146)、[ClientPrediction.cs:186–235](../src/THOIFNet/ClientPrediction.cs#L186-L235) | 积压的每个权威 PlayerState 都触发重放（Authoritative 内两次，Advance 又一次），同帧重复预测与物理查询 | 仅合并可证明被覆盖的连续状态，或缓存同输入／同物理状态的结果 | 保留死亡、能力变化、动作确认的顺序；不能简单只留最后一个状态（C05 不改线格式） |

**协议 26 要求**：
- 新旧消息类型编号不复用；`Protocol.Version` 改 26，协议 25↔26 双向拒绝写入断言。
- 新增编解码往返断言、乱序／丢包下的对话与 HUD 恢复断言。
- 回环与 balanced-100ms 双端验证对话、教学、Boss HUD 显示与 v1.1.0 一致（截图逐帧比对关键时刻）。

### WP7 · 低风险随同项与代码精简

| 条目 | 问题 | 改法与边界 |
|---|---|---|
| **A02** · [GameTypes.cs:24–55](../src/THOIFNet/GameTypes.cs#L24-L55) | `CallsAny` 按字节猜调用指令，可能把操作数误当指令；`AsyncStateMachines` 缓存每次 `ToArray` | 按 IL 指令长度解码并缓存调用索引；直接保留只读数组。修改前后导出已打补丁方法清单，断言逐项一致 |
| **A18** · [HeroPairStartup.cs:25–46](../src/THOIFNet/HeroPairStartup.cs#L25-L46)、[HeroPairStore.cs:286–329](../src/THOIFNet/HeroPairStore.cs#L286-L329) | 长配对历史在启动检查与连接时重复解析 | 同进程缓存已校验内容的不可变解析结果，运行态另取副本；磁盘读取、SHA 与提交链校验保留 |
| **B06** · [RenderBuffer.cs:83–103](../src/THOIFNet/RenderBuffer.cs#L83-L103) | 每节点每帧从最旧姿态顺扫 8/16 槽 | 最近区间快查或倒序查找；边界、同时间覆盖、插值和 0.1 秒外推上限不变。先测占比，可忽略则跳过 |
| **B07** · [ReplicaPoolBudget.cs:67–89](../src/THOIFNet/ReplicaPoolBudget.cs#L67-L89) | 满池淘汰时遍历全部资源桶 | 维护按优先级与最旧时间排序的索引；容量与淘汰规则不变 |
| **B11** · [ActorContexts.cs:136–162](../src/THOIFNet/ActorContexts.cs#L136-L162)、[ActorCallbacks.cs:68–85](../src/THOIFNet/ActorCallbacks.cs#L68-L85) | 角色归属热路径查父组件、反射取闭包字段 | 缓存 Collider→Bullet 引用与取字段委托；**不缓存最终归属**，池化重生／重挂／销毁时失效 |
| **B12** · [PlayerCollision.cs:26–63](../src/THOIFNet/PlayerCollision.cs#L26-L63) | 穿身碰撞校验失败时同帧重扫相同子树 | 复用 `PairsStillValid` 已取得的组件列表；保留逐对象校验与禁用再启用处理 |
| **B13** · [BattleVisuals.cs:117–164](../src/THOIFNet/BattleVisuals.cs#L117-L164) | 非拖尾特效也挂着每帧空 Update | 拖尾排空逻辑拆到仅拖尾使用的组件；其他特效的启用／禁用／销毁通知不变，不改变 Despawn 时机 |
| **B16** · [ActorCallbacks.cs:13–36](../src/THOIFNet/ActorCallbacks.cs#L13-L36) | 已注销的事件包装保留到角色重置 | 按事件名与实际注册数释放失效包装；保留多事件订阅与正确注销 |
| **B17** · [Performance.cs:119–131](../src/THOIFNet/Performance.cs#L119-L131) | 诊断层关闭时仍每秒格式化诊断文字 | 仅显示诊断层时生成文字，原始采样保留 |
| **D02** · [GameTypes.cs:15](../src/THOIFNet/GameTypes.cs#L15)、[GameTypes.cs:60–68](../src/THOIFNet/GameTypes.cs#L60-L68) | `DerivedFrom` 及专用字段无任何调用 | 删除（约 10 行）。其他反射入口不能以“无文本调用”判定为死代码 |
| **D03** · [BattleHud.cs:196–212](../src/THOIFNet/BattleHud.cs#L196-L212)、[Plugin.cs:52](../src/THOIFNet/Plugin.cs#L52)、[Plugin.cs:1052](../src/THOIFNet/Plugin.cs#L1052) | `HealthVisible` 只被测试读取；`LateCalls` 只供测试诊断却在生产每帧递增 | 声明、属性与递增一并移入 `THOIFNET_TEST` |
| **D04** · [PlayerMarkers.cs:527–618](../src/THOIFNet/PlayerMarkers.cs#L527-L618)、[CoopLobbyArt.cs:83–84](../src/THOIFNet/CoopLobbyArt.cs#L83-L84) | 两处各自运行时栅格化相同的几何箭头 | 改为内嵌预烘焙素材；尺寸、pivot、透明度、销毁所有权不变 |

### WP8 · 视进度纳入

| 条目 | 问题 | 纳入条件与边界 |
|---|---|---|
| **A08** · [NetworkSession.Lobby.cs:127–159](../src/THOIFNet/NetworkSession.Lobby.cs#L127-L159)、[HeroCamp.cs:81–110](../src/THOIFNet/HeroCamp.cs#L81-L110) | 首营预热要等切景才开始，3 秒准备倒计时没有被利用 | WP4 完成后纳入；倒计时期间有界预读玩家、首营与图鉴资源，取消即释放；不提前激活场景、初始化玩法或操作存档 |
| **A16** · [HeroFixedView.cs:258–305](../src/THOIFNet/HeroFixedView.cs#L258-L305)、[HeroSelectionView.cs:98–116](../src/THOIFNet/HeroSelectionView.cs#L98-L116)、[CombatTips.cs:138–156](../src/THOIFNet/CombatTips.cs#L138-L156) | 客机对话、教学、选房、宣言反复克隆原版对象并剥离脚本 | B10、C02 完成后纳入；预建只读模板、有界复用；重置文字、动画、透明度和焦点；保持客机原生剧情／奖励回调禁用 |
| **B15**（部分）· [PlayerMarkers.cs:91–111](../src/THOIFNet/PlayerMarkers.cs#L91-L111) | 描边首次使用时现场生成 alpha mask，预热只覆盖换色 | 仅在开启描边时预热 mask；换色整图的内存优化随 B14 推迟 |

### WP9 · CI（F05）

- 新增 `.github/workflows/ci.yml`：Windows runner 构建不依赖原版程序集的纯 .NET 断言工程，运行 Debug／Release 断言与 Python 测试（含打包溯源测试）。
- **不上传任何原版游戏程序集**；需要原版资源的实机验证继续在本地合法环境执行。
- 若部分断言工程依赖原版程序集，先拆出可独立编译的部分，其余在工作流中注明跳过。

---

## 5. 推迟项

| 条目 | 内容 | 推迟原因 | 去向 |
|---|---|---|---|
| **C06** | 客机垂直方向视觉预测（当前只预测水平 X） | 功能性扩展；普通长按起跳的影子预测误差超限，需逐动作验证（落地、已进入飞行等可先行） | 后续版本 |
| **B14** | 描边由每人 4 份额外人物网格改为单次描边／屏幕掩码 | 涉及透明、Spine 裁剪、遮挡、排序、宽度等渲染正确性；功能默认关闭；须在低配客机 GPU 实测 | 后续版本，与 B15 内存部分一起 |
| **D01** | `LiteNetLib.Unity` 7 个覆盖文件（4,160 行，其中 4,092 行与固定上游 `aa6d03e` 相同）改为“固定上游＋构建补丁” | 只减维护重复（净少约 3,946 行），不提速；改动构建与溯源链，需逐文件校验生成结果与当前覆盖文件一致 | 1.2.x |

---

## 6. 验收标准

### 6.1 发布闸门（全部满足才可发布）

1. 生产／测试构建 0 警告、0 错误；生产 DLL 0 个测试类型。
2. C# Debug／Release 断言、Python 测试全部通过，断言数不少于 v1.1.0 的 4,091 项，且包含 F01–F04 与协议 26 新增断言。
3. F01–F03 故障注入回归通过；F04 安装场景通过。
4. 协议 25↔26 双向拒绝；协议 26 编解码往返、乱序／丢包恢复断言通过。
5. **以最终测试 DLL 重新执行完整玩法矩阵**，不沿用旧构建证据：房间创建／加入／请离／第三人拒绝、取消准备与倒计时、地图仪邀请与冲突交互、8 位 Boss 合作与多次营地恢复、受控勇者七战及结算、罗盘／配装／加载／战斗期间退出及断线、手账背景与离房回归、720p／1080p／1440p 布局。
6. 四份正式 Save XML 在全部测试期间前后 SHA-256 一致；历史配对档夹具可读回并延续提交链。
7. 隔离双端客机 16／8 槽零错配；闲置池峰值在预算内。
8. 性能：每个高优先条目在同构建 A/B 或前后对照中**不劣化**，且在其目标场景有可测改善；无改善的条目回退，不为完成清单而保留。
9. 离线安装器全流程通过：新装、1.1.0→1.2.0 升级、卸载、取消、非法游戏版本、不兼容加载器、缺失 `winhttp.dll`。

### 6.2 补充验证（尽力完成，如实记录，不作为发布闸门）

- 真实第二台电脑直连、公网直连、Sakura Frp。
- 代表性低配客机（集显或 4 核以下）帧耗时。
- 60–120 分钟长局的内存与帧耗时趋势。
- 实体手柄操作。
- 扩展弱网矩阵：balanced-100ms、asym-20-100、asym-100-20、jitter-30ms。

未完成的项目在 PROGRESS.md 中保持“待验证”，不得写成已验收。

---

## 7. 风险与对策

| 风险 | 相关条目 | 对策 |
|---|---|---|
| 池化复用导致旧状态混入（错误归属、残留粒子、网络 ID 冲突） | B01、B02、A11、B11 | 每次出生强制新 ID＋全量重置；测试构建 A/B 开关；注册键与 16／8 槽零错配作为闸门 |
| 缓存资源在换场后失效（白底类问题） | A04、A06、A16、A17 | 缓存持有资源句柄；换场／原版缓存释放时显式失效；离房、请离、断线、重开房回归 |
| 异步化改变时序，破坏“双方资源齐备才开战”等屏障 | A05、A08、A14 | 屏障逻辑不变，只改等待方式；故障注入覆盖取消与失败 |
| 差量同步丢包或乱序后客机显示错乱 | C02、C03、C04 | 基线＋版本号机制；版本不匹配即请求或等待完整基线；弱网下截图比对 |
| 补丁扫描改动漏补必要方法 | A01、A02 | 导出已打补丁方法清单，修改前后断言逐项一致 |
| 异步回读增加完成延迟与内存 | A03 | 卡顿、可用时间、内存三者综合判断 |
| 优化收益落在测量噪声内 | 全部 | WP0 先确定离散度；不显著的改动回退 |
| 修改覆盖文件影响溯源 | C01 | 同步更新覆盖文件哈希与打包溯源测试 |

**回退策略**：每个条目独立提交。任一条目导致闸门失败且当期无法修复时，直接回退该提交，不阻塞其余条目发布。协议 26 三项（C02–C04）若需整体回退，协议号同时退回 25。

---

## 8. 实施顺序

```mermaid
flowchart LR
    W0["WP0 基线与测量"] --> W1["WP1 正确性修复"]
    W0 --> W9["WP9 CI"]
    W1 --> W2["WP2 离房与结算"]
    W1 --> W4["WP4 加载切景与缓存"]
    W0 --> W3["WP3 弹幕热路径"]
    W4 --> W5["WP5 UI 与启动"]
    W5 --> W6["WP6 协议 26 网络"]
    W3 --> W7["WP7 随同与精简"]
    W4 --> W8["WP8 视进度纳入"]
    W6 --> W8
    W2 --> F["功能冻结与全量验收"]
    W6 --> F
    W7 --> F
    W8 --> F
    W9 --> F
    F --> R["打包发布 v1.2.0"]
```

各阶段以出口条件和发布闸门为准，不设固定日期。

---

## 9. 交付物

- 源码：各条目独立提交；`AssemblyVersion=1.2.0.0`；`Protocol.Version=26`。
- `docs/test-results/1.2.0/build.json`、`verification.json`：基线、各工作包对照、最终矩阵、安装器、存档哈希，均绑定 DLL 指纹。
- 电梯尖峰测量结论（写入 verification.json，并在 PROGRESS.md 摘要）。
- `.github/workflows/ci.yml`。
- 更新 `CHANGELOG.md`、`README.md`、`docs/PROGRESS.md`、`docs/VALIDATION.md`、`docs/NETWORK.md`（协议 26 变化）；发布说明注明“与 1.1.0 及更早版本不互通，双方需同步升级”。
- Release 资产：离线安装器、Win64 ZIP、源码 ZIP、manifest 及哈希。

---

## 附录 A · 条目总表

| 条目 | 简述 | 处置 | 工作包 |
|---|---|---|---|
| F01 | 营地异步任务错误被覆盖 | 必做 | WP1 |
| F02 | 装备预热异常锁死准备 | 必做 | WP1 |
| F03 | Boss 回营失败卡在过渡态 | 必做 | WP1 |
| F04 | 安装器接受残缺加载环境 | 必做 | WP1 |
| F05 | 仓库级 CI | 必做 | WP9 |
| A01 | 启动补丁分片 | 高优先 | WP5 |
| A02 | 补丁扫描按 IL 解码与缓存 | 随同 | WP7 |
| A03 | 房间页异步回读与分批构建 | 高优先 | WP5 |
| A04 | 罗盘／配装页面缓存复用 | 高优先 | WP4 |
| A05 | 装备预热并行化 | 高优先 | WP4 |
| A06 | 预热缓存按差集更新 | 高优先 | WP4 |
| A07 | Buff 依赖图缓存 | 随同 | WP4 |
| A08 | 倒计时期间预读首营 | 视进度 | WP8 |
| A09 | 胜利演出异步预热 | 高优先 | WP4 |
| A10 | 切景按角色分配状态 | 高优先 | WP4 |
| A11 | 同场重试保留实例池 | 高优先 | WP4 |
| A12 | 创建／销毁时间预算 | 高优先 | WP4 |
| A13 | 离房不等性能报告 | 高优先 | WP2 |
| A14 | 存档收尾改协程等待 | 高优先 | WP2 |
| A15 | 暂停设置首次预备 | 随同 | WP5 |
| A16 | 客机对话模板复用 | 视进度 | WP8 |
| A17 | 资源未命中索引化 | 随同 | WP5 |
| A18 | 配对历史解析缓存 | 随同 | WP7 |
| B01 | 弹幕同步元数据复用 | 高优先 | WP3 |
| B02 | 弹幕绑定路径缓存与去重 | 高优先 | WP3 |
| B03 | 骨骼动画索引共享 | 高优先 | WP3 |
| B04 | 同步流实体索引 | 高优先 | WP3 |
| B05 | 隐藏节点提前跳过 | 高优先 | WP3 |
| B06 | 姿态查找优化 | 随同（占比可忽略则跳过） | WP7 |
| B07 | 满池淘汰索引 | 随同 | WP7 |
| B08 | 房间页按变化刷新 | 随同 | WP5 |
| B09 | HUD 组件缓存与按变化写入 | 随同 | WP5 |
| B10 | 客机对话组件缓存 | 随同 | WP5 |
| B11 | 归属查询缓存 | 随同 | WP7 |
| B12 | 碰撞校验复用组件列表 | 随同 | WP7 |
| B13 | 拖尾 Update 拆分 | 随同 | WP7 |
| B14 | 描边渲染重做 | 推迟 | 后续版本 |
| B15 | 描边按需预热 / 换色内存 | 部分视进度，其余推迟 | WP8 / 后续版本 |
| B16 | 失效事件包装释放 | 随同 | WP7 |
| B17 | 诊断文字按需格式化 | 随同 | WP7 |
| C01 | 可靠通道轻量计数 | 高优先 | WP3 |
| C02 | 对话差量同步 | 高优先（协议 26） | WP6 |
| C03 | 对话子节点 motion 流 | 高优先（协议 26） | WP6 |
| C04 | HUD 静态信息按版本发送 | 高优先（协议 26） | WP6 |
| C05 | 积压状态合并重放 | 高优先 | WP6 |
| C06 | 垂直视觉预测 | 推迟 | 后续版本 |
| D01 | LiteNetLib 覆盖文件改构建补丁 | 推迟 | 1.2.x |
| D02 | 删除无调用派生类型缓存 | 纳入 | WP7 |
| D03 | 测试专用成员条件编译 | 纳入 | WP7 |
| D04 | 箭头改内嵌素材 | 纳入 | WP7 |
