# THOIFNet 稳定性集中修复总审

## PR #4 收尾复核（2026-11-18，香港）

**总审结论为可冻结本机隔离双端的稳定基线。** 本轮确认并修复了 STAB-007 的生产路径。Visual 的飞行失败属于测试采样问题，修正后保留原有断言。两次普通退战及一次定点迟到暂停均在同一冻结 DLL 上完整通过。

### STAB-007 根因与修复

- 冻结的诊断构建第二轮复现了历史故障。主机发送 `Lobby` 后才发送 `Prepare(3)`，客机同帧先读取 `Lobby.Selecting=true`，再接受 `Prepare`。客机在帧 18604 发起场景切换，`InBattle=false`、`Time.timeScale=1.00`，战斗场景当时仍在卸载流程中。
- 下一帧收到迟到的 `Pause(true)` 后，客机将时钟改成 0，游戏时间停在 **78.912 s**。在实时时间 **128.752 s**，活动场景已经是有效且已加载的 `MainPanel`，战斗场景查不到，原生菜单存在且父对象已激活，但菜单自身关闭。`MainPanelScenePrucedure.OnEnter` 安排了按缩放时间运行的菜单回调。到实时时间 **156.887 s**，游戏时间仍为 **78.912 s**，所以没有进入 `MainMenuPanel.Show / DelayShow`。客机正确保留了隔离存档，主机正常显示菜单并到达选关。这组日志确认了旧暂停包冻结原生定时器；`EncounterUI` 未构建是 `Active` 安全门控保持的结果。
- 正式改动只有 `NetworkSession` 的客机暂停收包路径。先读出并按协议 8 校验负载。当 `!InBattle` 收到 `Pause(true)` 时，在写入暂停标志、时钟、音频及原生暂停面板之前忽略该值。保留退出期间的 `Pause(false)` 和战斗中的正常暂停。沿用有序控制通道、主机权威、菜单就绪与场景安全的双重等待、原生初始化以及原存档恢复次序。
- `THOIFNET_EXIT_TRACE=1` 仅在隔离测试构建记录退出按钮、目标页、`Prepare`、原生场景及菜单初始化、等待和存档恢复。读取原生静态字段以免创建正在观察的菜单。另以 `THOIFNET_EXIT_LATE_PAUSE=1` 在第三局 `Prepare` 后通过原网络发送一条迟到的暂停消息，复现同一包序。两个普通复测关闭注入。

### Visual 诊断与修正

- 历史首跑在目标飞行阶段实际进入了地面 `Sprint`，复测时处于离地 `Fly`。直接回归旧测试时，第一帧实际采样在计划起点后 **66 ms**，测试的跳跃区间只有 **60 ms**。最终记录 `jumpEmitted=False sprintEmitted=True sawFlight=False`，准确复现了 `Flight did not execute for actor 1`。当时 P1 的 FSM 初始为 `Normal`，在地面，能量充足，未暂停。
- 仅调整 `VisualTest` 的 P1 驱动。第一次实际采样作为输入和随后的表现取样起点，原生跳跃和冲刺的间隔、总等待上界和 `sawFlight` 断言保持原值。P2 继续使用既有网络 cue。跳跃和冲刺提交分别记录，方便区分未提交与原生拒绝。

### 最终冻结构建及结果

- 冻结源码提交 `705dd2712e16066f06d7c1e4dbf817fadc5ab542`。默认和测试 Release 构建均为 0 警告、0 错误。默认 DLL 类型清单确认观察补丁、测试桩及 Player Shell 类型没有进入默认构建。
- 测试 `THOIFNet.dll` SHA256 `d9c0b0e2b37ea0ca6f0be5dfdb8f9f876c80cd66698f5320b39f249373942db2`
- 测试 `LiteNetLib.dll` SHA256 `fe1bc58611754107d2fda645281dfc07ec8c7ae8c9faea4de2e46de7ea152bc2`
- 默认 `THOIFNet.dll` SHA256 `1df1f5552f08c70827e8b73d740fba3ab5780023f65abb13bd7d3e8a36140e98`

| 验收项 | 结果 | 关键证据 |
| --- | --- | --- |
| 协议及传输 | PASS | 3108 项断言，保留协议 8、原消息编号与负载。握手仍要求两端游戏和 Mod 指纹相同。 |
| Frontend 连续两轮 | PASS / PASS | 两轮各记录主机 78、客机 59 项检查。连续两次重启至 Epoch 3；客机先退出，双端保持连接并在同一选关页。同房再次入战进入 Epoch 4；主机再退出，双端保持连接并完成正常离房。 |
| Frontend 定点迟到暂停 | PASS | 主机在 `Prepare(3)` 后发出真实暂停包。客机在 `InBattle=false` 收到 `true`，时钟保持 1。原生 `Show / DelayShow` 仍按序执行。恢复存档前，两端都记录战斗场景查不到且主菜单已在层级中激活。 |
| Visual | PASS | 两次 P1 飞行先在 `elapsed=0.000` 提交跳跃（Y 速度 11），后进入 `Fly`。保留原有断言，完成 11 次冲刺、28 个阶段效果，客机 2838 个快照及 4078 次池复用。 |
| Response | PASS | 100 次点按，客机反馈 P95 7.83 ms；主机接受 101 次冲刺、1 次飞行，拒绝 0。 |
| Flow | PASS | 主机 17、客机 58 个通过标记，推进至第 5 阶段并完成清理。 |
| Input | PASS | 七个武器轮次。定点断流后主机重新接受真实射击，保持位失效约 703 ms，新增边沿 0。 |
| Network | PASS | 普通回环 221 个快照。双方正常清理，客机恢复原存档引用和原生 HUD。 |
| 双向强制断线与 NET-LIFE-001 | PASS | 终止任意一端后，两次存活端均报告 `DISCONNECT CLEANUP PASS`，无可见副本，原生 HUD、存档和时钟恢复。被终止端缺少正常标记，脚本退出 1，原样保留。 |
| 同 DLL 弱网 Input | PASS | 七个武器轮次。主→客 255 个丢包、7252 次到期顺序倒置，客→主 71 个丢包、836 次倒置，游戏脚本退出 0。 |

12 轮均核对冻结 DLL 和四份正式存档的前后 SHA256。最终 Unity 日志未出现原生菜单超时、World 阶段失败、网络处理失败或异步协程异常中止。原版 Addressables 缺图与 DOTween 捕获的目标空引用警告及其行号留在原始档案，证据将 DOTween 的这些记录标为 `native-dotween-warning`。

### 审查与基线建议

- 本轮生产变更 `253a093` 已具备在 PR #4 当前有序退战流程上的合并证据。正常退战、迟到暂停、原生暂停、重启、输入及断线均已实测。单独移植客机守卫时需要同时保留已验证的 `Lobby` / `Prepare` 与 `InBattle` 时序。
- Visual 的 `8ee920b` 和阶段记录属于独立测试改动。正式版类型审计已确认隔离。初轮资源、字体、危险物和演出故障注入维持历史的未验证结论。这些生产改动若单独申请批准，需拆分审查并补测。
- 可以把本地隔离双端和已测弱网范围作为下一轮原生复用的受控基线。真实远程多机与其他 Boss 未在本轮验证。PR 保持 Draft，下一轮实验等待审查。

### 本轮测试命令与复现档案

```powershell
dotnet build src/THOIFNet/THOIFNet.csproj -c Release --nologo -t:Rebuild -o $defaultDllDir
dotnet build src/THOIFNet/THOIFNet.csproj -c Release --nologo -t:Rebuild -p:THOIFNET_TEST=true -o $testDllDir
dotnet run --project tests/THOIFNet.Tests.csproj -c Release --nologo
dotnet build src/LiteNetLib.Unity/LiteNetLib.Unity.csproj -c Release --nologo
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $gamePath -Mode $mode -Validation -TimeoutSeconds $timeout -PublishedPlugin $testDllDir
```

- 两次普通 Frontend 设置 `THOIFNET_FRONTEND_STABILITY=1` 和 `THOIFNET_EXIT_TRACE=1`。主机输出 `STABILITY start role=host` 后，按脚本打印的隔离进程 PID 依次激活主机和客机窗口。Unity 断言确认主机真实失焦。
- 定点 Frontend 同时开启 `THOIFNET_EXIT_LATE_PAUSE=1`。Visual 使用 `THOIFNET_VISUAL_FLIGHT_TRACE=1`，断流 Input 使用 `THOIFNET_STABILITY_INPUT=1`。其余场景清除这些开关。
- 双向断线使用 `THOIFNET_EXPECT_DISCONNECT=1`。客机日志出现 `Native client HUD initialized for P2` 后先校验可执行文件位于隔离目录，再分别终止一个测试进程。存活端单独判定，脚本保留因被终止端缺失正常完成标记而产生的非零退出码。
- 弱网测试沿用仓库内 `Test-ImpairedNetwork.py`，单向 50 ms 延迟、20 ms 抖动、1% 随机丢包、每 17 秒 120 ms 突发丢包。使用同冻结 DLL；向中继进程启动的游戏测试传入 `-PublishedPlugin` 与 `-Validation`。[中继复现命令](#复现命令)
- 每轮锁定并比对四份正式存档。各轮模式、开关、超时、原始 Unity 日志 SHA256 和关键行见机器可读证据。诊断失败和初轮报告分别保留。[本轮机器可读证据](test-results/stability-round/pr4-follow-up.json) · [初轮证据](test-results/stability-round/summary.json)

## 初轮稳定性验收（历史记录）

2026-11-18（香港时间）。本轮基于 0.5.5 主干建立 `fix/stability-round`，完成整合、隔离运行、验收和归档。

## 正式构建行为变化

| 范围 | 改动 |
| --- | --- |
| 战斗重启 | 主机统一通过新轮次启动，增加 Epoch 和房间修订号，清理旧输入、队列、就绪状态、客机预测和两端世界缓存。主机重新扫描本轮 Player。输入边沿和逐帧应用保留 PR #2 已核实的 Unity Player 存活检查。 |
| 战斗退出 | 客机发送既有的 `PreparationBack(revision)`，等待主机下令。主机先在可靠有序通道发布选关目标，再发送 `Prepare(epoch)`。结果页回配装仍使用同一清理流程。每轮只接受一次清理指令。退房与重启中的请求由本轮状态门控。 |
| 暂停 | 主机允许失焦时处理远端请求。确认已打开且原生继续按钮可操作后才发布暂停。重复请求合并，原生拒绝或面板不可用时恢复并回复。重复打开请求不撤销原请求的超时回调。重启和离房使旧请求失效。练习专属按钮在联机中保持禁用。 |
| 副本与贴图 | 明确空 Sprite 时把渲染器和已应用名称一并清空。对象池复用时清空旧实体 Sprite。非空缺图会按秒限频查找且在资源就绪后重新应用。清理时重置场景贴图缓存。动画、网络时间和预测沿用原来的路径。 |
| 输入 | 通道长间隔后清除旧保持位，从恢复批次中最新接受的样本恢复持续射击位。被该快照覆盖的延迟射击边沿仅确认。冲刺、跳跃、技能和切换仍由原边沿驱动。 |
| 资源与演出 | 选关资源或字体失败时记录错误并释放遮罩，当前会话按 2 秒间隔重试。选关或装备页退出时，已作废的加载协程不能显示被销毁的页面。缺失危险物预制体最多尝试 5 次，其他实例化异常销毁本次创建的精确容器后重新抛出。开场或结算动画无法完成超过 30 秒，以及检查演出失败时，记录未完成状态，走既有离房路径。 |
| 离房与存档 | 保留 NET-LIFE-001 的连接门控。只有主菜单可用且当前场景已离开本轮战斗时才归还原存档引用和原生统计引用。30 秒未满足时记录原因和场景状态，保留隔离引用并提示退出游戏。失败门控拒绝新开或加入房间。战斗资源在场景清理期间继续有效，原生能量 HUD 在 Player 销毁后停止更新。 |

### 协议决策

保留协议 8，消息编号和负载形状保持原样。现有有序控制通道可以传达目标页面及同一轮次的清理命令。每次 Begin 消息原本就携带房间修订号及 Epoch，本轮用它们撤销跨轮次的旧请求。候选的协议 9、新 `ReturnSelection` 消息及更长的返回请求负载均未纳入。连接继续比较协议、游戏和 Mod 文件指纹，两端需要完全相同的 Mod DLL。

### 取舍

- 采用 PR #2 的存活检查及容器归属清理思路。两端新轮次的 `World.Clear()` 已重置扫描标志，省去另一个重启中逐帧修改扫描标志的路径。
- 采用候选的贴图置空和资源限频重试思路，将危险物重试窄化到预制体尚不可用。候选中将演出检查失败或超时继续记为完成的做法未纳入。
- 继续沿用客机现有副本、网络动画和表现预测，界面素材全部沿用游戏原版。未纳入候选中按固定时长判断菜单已打开的方案，冻结以原生继续按钮可操作为准。

## 冻结构建

- 源码提交 `2de2238c2b3eb0016000c87ab835455edd683360`。默认和测试构建均为 Release，均成功编译。
- 测试 `THOIFNet.dll` SHA256 `a07cb378c50b6b369bfda0e6a6b9d405d6fe814a486a28d278e27cbb745d8fc7`
- 测试依赖 `LiteNetLib.dll` SHA256 `b215bdba34a489072a523f5effbdb82850261a047ddfe5e4ff7a4e9d2daf4d66`
- 默认 `THOIFNet.dll` SHA256 `0a445affb9686d2346cc384fdd3d29b7ee0e61020a403a616c96118ee34ec8e9`
- 默认 DLL 类型清单确认已剥离 Frontend、Input、Player Shell 与副本 StateAudit 测试类型。协议测试通过 3108 断言。
- 源码变更 13 文件，合计新增 1235 行、删除 142 行。其中两个测试文件新增 518 行、删除 9 行。

## 冻结构建验收

**总审结论为未达到下一轮原生复用实验所需的稳定基线。** 同一构建已实测存在客机退战后无法回到选关的路径。生产安全门控在该路径保留隔离存档，提示退出游戏。通过的检查可作为后续排查的复现基准。

| 测试 | 本轮结论 | 可核验结果 |
| --- | --- | --- |
| Frontend 前端与生命周期 | 首跑失败 | 正常前端流程到达双端 PASS。定点流程确认原生暂停在主机失焦时打开，实际按钮触发两次重启，双方 Epoch 依次为 1、2、3。主机换用新 Player，客机新轮次有快照和可见副本。客机点退出后，主机返回选关并保持连接，客机 `Cooperative leave timed out; original save references retained (battle scene active=False)`，之后等待选关超时。 |
| Frontend 同 DLL 复测 | 失败，已复现 | 相同 DLL 重现客机退战。`frontend-focus-transfer/client-unity.log` 和 `frontend-focus-retry/client-unity.log` 均在相同状态报告超时。选关协议已把 `Selecting` 置为真，客机仍缺少原生主菜单与选关页，因此未完成再次入战或离房。 |
| Response | 通过 | 主机接受 101 次冲刺和 1 次飞行，拒绝 0 次。客机完成 100 次点按，反馈 P95 为 7.355 ms。 |
| Visual | 首跑失败 | 主机在短／长飞行检查内报 `Flight did not execute for actor 1`。首跑日志和快照完整保留。 |
| Visual 同 DLL 复测 | 通过 | 同一 DLL 完成 11 次冲刺、28 个阶段效果，客机收到 2839 个快照，记录 4152 次副本池复用。首跑 P1 飞行缺失的原因仍未确认。 |
| Input | 通过 | 原测试完成 7 个武器轮次。 |
| Input 定点断流 | 通过 | 客机保持射击键不放，断流窗口 1 秒。主机旧保持失效约 727 ms，恢复后接受真实射击 1 次，新增边沿 0，客机收到 288 个快照。同帧计数不足以单独证明每个断流帧均无出弹。 |
| Flow | 通过 | 主机 17 条、客机 58 条通过标记。推进到第 5 阶段，客机记录 4063 次副本池复用、1061 次创建，原生 HUD 与背景回归完成。 |
| Network | 通过 | 正常回环 221 个快照。结束后原生 HUD 和原存档引用恢复。 |
| 双向实际断线 | 两个存活端断言通过 | 分别终止主机和客机进程，另一端均报 `DISCONNECT CLEANUP PASS Active=False LeavingRoom=False visualsInactiveIncl=none save=True hud=True timeScale=1`。脚本退出码 1 保留，被终止进程缺少通用测试的正常完成标记。 |
| Input 本机弱网中继 | 通过 | 7 个武器轮次完成，主→客记录 311 个丢包、7294 次到期顺序倒置，客→主 83 个丢包、838 次倒置。游戏脚本退出 0。 |

各轮锁定并核对四份正式存档。正式存档和双方使用的冻结 DLL 均有 SHA256 检查。失败日志与通过日志并列保留。


## 复现命令

在已配置游戏程序集和 BepInEx 引用的仓库中执行以下 PowerShell 命令。所有隔离游戏运行使用同一份 `$testDllDir`，每轮前后核对 `THOIFNet.dll` 和 `LiteNetLib.dll`。游戏启动脚本自动使用隔离存档、锁定四份正式存档并在收尾校验 SHA256。

```powershell
dotnet build src/THOIFNet/THOIFNet.csproj -c Release --nologo -t:Rebuild -o $defaultDllDir
dotnet build src/THOIFNet/THOIFNet.csproj -c Release --nologo -t:Rebuild -p:THOIFNET_TEST=true -o $testDllDir
dotnet run --project tests/THOIFNet.Tests.csproj -c Release --nologo
dotnet build src/LiteNetLib.Unity/LiteNetLib.Unity.csproj -c Release --nologo
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $gamePath -Mode $mode -Validation -TimeoutSeconds $timeout -PublishedPlugin $testDllDir
```

- Frontend 设置 `THOIFNET_FRONTEND_STABILITY=1`。待主机日志出现 `STABILITY start role=host`，根据脚本输出的隔离进程 PID 依次激活主机、客机窗口。由 Unity 的 `Application.isFocused` 和 Win32 前台窗口分别记录失焦证据。
- Input 断流定点设置 `THOIFNET_STABILITY_INPUT=1`，标准 Input 测试清除此变量。
- 双向异常断开使用 Network 和 `THOIFNET_EXPECT_DISCONNECT=1`。在客机日志出现 `Native client HUD initialized for P2` 后核对复制路径，分别终止隔离主机或客机 PID。正常 Network 模式清除此变量。故障注入在存活端检查清理状态，通用脚本仍会报告缺少被终止进程的正常标记。
- 每轮退出后清除本轮测试的环境变量。精确超时、命令开关、进程退出码、Unity 日志 SHA256 和关键原始行见 [机器可读证据](test-results/stability-round/summary.json)。原始输出、故障日志和性能文件保存在本机 `D:/Project/Dongfang/.cache/stability-round-validation`。

- 弱网 Input 使用仓库既有的 `scripts/Test-ImpairedNetwork.py` 与默认参数，单向延迟 50 ms、抖动 20 ms、随机丢包 1%、每 17 秒突发丢包 120 ms。脚本没有冻结构建参数，本次在进程启动处追加 `-PublishedPlugin` 和 `-Validation`，用下述命令复现，无需修改仓库脚本。

```powershell
$env:THOIFNET_SUITE_RELAY_GAME = $gamePath
$env:THOIFNET_SUITE_RELAY_DLL = $testDllDir
@'
import os, sys
from pathlib import Path
p = Path("scripts/Test-ImpairedNetwork.py").resolve()
source = p.read_text(encoding="utf-8")
launch = "timeout_seconds], env=env"
assert source.count(launch) == 1
source = source.replace(launch, 'timeout_seconds, "-PublishedPlugin", os.environ["THOIFNET_SUITE_RELAY_DLL"], "-Validation"], env=env')
sys.argv = [str(p), "--game-path", os.environ["THOIFNET_SUITE_RELAY_GAME"], "--mode", "Input"]
exec(compile(source, str(p), "exec"), {"__file__": str(p), "__name__": "__main__"})
'@ | py -3 -
```

## 调试中复现的故障

| 原始记录 | 故障 | 处理 |
| --- | --- | --- |
| `candidate-v2/frontend-focus-transfer` | 两轮重启后，原生 `PausePanel.Update` 重新启用了联机中无效的练习按钮。 | 在已有暂停菜单补丁中保持禁用。 |
| `candidate-v3/frontend-focus-transfer` | 客机点退出后，双端在 `CombatTips.Report` 中访问已提前释放的战斗资源。 | 资源释放移到战斗清理路径，由其持有至清理报告结束。 |
| `candidate-v4/frontend-focus-transfer` | 两端已通过客机退出、同房再进和主机退出，主机回主菜单后 `EFollow2.Update` 访问被销毁的 Player。 | 在现有原生 HUD 门控检查 Player 存活。 |
| `candidate-v5/frontend-focus-transfer` | 主机退回选关后，客机旧装备页协程恢复执行，`NativeLobbyPage.Reveal` 遍历已销毁的 GameObject。 | 两个原生房间页面在显示前再次检查加载代和页面归属。 |
| `candidate-v6/frontend-focus-transfer` | 主机推进选关后，客机测试协程仍在要求选关页可见，双端在第二次进战前超时。 | 测试桩等客机完成建页后再触发主机原生按钮，保留谓词和失败日志。 |
| `candidate-v7/frontend-focus-transfer` | 双端已通过退战并保留连接，随后离房时 `GameManager.CheckAchievement` 在空原生槽位上触发空引用。 | 原生方法 IL 偏移 `0x012f` 位于非空统计条件下的 `SaveManager.CurSave1Data` 访问。同步恢复原生原始统计引用，包括空引用。 |

调试构建的普通回归和断线成功保留在各自目录。早期断流测试记录了功能恢复，但整个脚本因 129 帧快照低于原有要求而失败。最终构建延长了观察窗口，沿用同样的原有通过条件。以上结果均各自带构建标签。

## 剩余验证范围

- 隔离双开覆盖本机回环。真实两台电脑、长期跨网、各 Boss 和其他操作系统未覆盖。
- 暂停菜单原生拒绝与重复暂停请求共存的分支已修正计时器失效，缺少同一构建内的定点运行证据。连续 ESC 压力序列也未逐组注入。
- 对象池、背景、动画及两端表现由正常 Visual 和 Flow 覆盖。明确置空某一个 Renderer、晚到的 Sprite、永久缺失危险物预制体和字体故障，尚缺逐项注入后恢复或清理的观察。正式构建对真实失败保留错误日志。
- 战斗退出与重启分别经双端按钮触发。未逐一放大旧 Epoch 返回／重启消息、切场景中断线和 30 秒清理或演出超时等交叉场景。留存 Unity 原生 Addressables 缺图及字体警告。断流测试仅证明这条保持射击恢复路径，没有穷举每个延迟释放边沿组合。
