# 三轮实验成果收敛

起点 `5425db31d4d69352480250244bf7e479780bbeaf`，正式参考 `5fd0555866b7ce4626801567a7c78f6c3ec4d6bf`。协议 8。游戏程序集 SHA256 为 `3d75ea6939c9c939a94ca8024fae29ed31d0594e90fb52d4cbe3b3b84824a7bb`。

基线已经包含第二轮对死亡和复活 Actor scope、主机操作门、15 秒墙钟加暂停等待和跨轮协程的修复。其余三个原生候选仍在各自实验分支。下表的历史原始记录按照各报告指向的本地证据目录保存。

| 问题与版本 | 证据类别 | 影响与调用链 | 重现与本轮去向 |
| --- | --- | --- | --- |
| B1，基线旧暂停路径 | 三轮弱网已复现 | 主机的 `Show → PanelBase.Show → DelayShow` 在有序取消后打开页面并冻结双方。取消只撤销 `VerifyRemotePause`。 | 第三轮 `impaired-off` 的三条有序请求。独立修复。 |
| B2，基线旧暂停路径 | 三轮复活已复现 | 主机 P2 的 `PauseOpen` 在 P1 复活改变 Ambient 后遗留，导致 P2 后续拒绝受击。 | 第三轮 `revive-off`。改成写回打开时的 Player。 |
| C，基线即时客机路径 | 静态确认，待实际输入复测 | 写请求在本地 Show 的守卫之前，未开页时第二次 ESC 根据面板可见性重复请求打开。客机预先冻结战斗时钟。 | 夹具经 InputMgr 处理路径发两次 ESC 并拒绝／延迟主机。保留即时反馈。 |
| D1，基线 HUD 热回合 | 静态确认，待定点数据及绘制复测 | `WorldReplication.Clear → BattleHud.Clear` 只清成本视图。下一轮 `Capture` 时 Boss 缺席分支保留对象字段，会随新 Epoch 发送。 | 已有 Boss 数据后重启，在首次真实 Capture 注入 Boss 缺席，再核对新 Epoch 客机字段及画面。 |
| D2，第一轮开场候选 | 候选已复现，基线静态对照 | 候选复制原生淡入 alpha 的代码位于客机 50 ms 刷新节流之后。采用路径直接将独立血条 alpha 置 1，原生面板动画由 Tween 推进。 | 基线路径无该 alpha 跟随；沿用现有数据与渲染节奏。 |
| E，基线、第三轮和原版夹具 | 设置失败已复现，正常模式根因待隔离 | 无绑定键的手柄提示进入键盘字典。原生 `PausePanel.Back` 另读 `Singleton<SettingData>`。回主菜单时的 `PausePanel.Update` 空引用目前被 Finalizer 吞掉。 | 分开记录实际设备、保存单例及面板引用，使用正常战斗路径复测。 |

## 提取与边界

- 第一轮提供 Boss 数据风险和渐显观测，第二轮提供本轮起点及角色归属证据，第三轮提供暂停复现与弱网对照。固定 HUD 实验（未合并历史实验记录） 固定复活实验（未合并历史实验记录） 固定暂停实验（未合并历史实验记录）
- 主机仍持有两个权威 Player、状态机及全部伤害、技能和消耗。客机继续用 P2 视觉副本、移动和冲刺预测。保留协议 8 和握手的 DLL 指纹校验。本轮新 DLL 双方均需安装。原生 HUD 进入链、客机 Player shell、复活 `ResetStateData` / `GZZY` 和第三轮等待确认再打开的完整原生暂停候选均留在历史实验分支。
- `3a80dcb` 绑定面板、会话、Epoch 和尝试，保留主机 `PausePanel.Show → PanelBase.Show → DelayShow` 与 `Hide → PanelBase.Hide → DelayHide` 及原计时通道。取消同时撤销登记和身份。PETimer 先派发再处理删除，所以每个转场委托还要检查所属尝试。原生 Pause 的 0/20/80 ms 音频回调、对话隐藏、面板 Tween 跟随同一次操作。回合或离房同步清理该面板的动画、任务和设置子页。
- `2240931` 记录原生 `DelayShow` 实际写入 `PauseOpen` 的实例。关闭与冷却写回该 Player。Ambient 变化时跳过 `Hide` 中可能对其他演员执行的 `Static → Normal`。P1 观战时由存活 P2 的原生 Player.Update 检查房主的 Start 输入及原生暂停条件。复活的共享时钟仍由主机暂停流程控制。
- `7cb6ab4` 记录客机最新意图，首画保留现有即时原生页面和淡入。请求、可见、可操作和权威状态分别观测。主机 `Message.Pause` 驱动客机的战斗时钟、音频和 Pause/Resume 事件。待确认菜单拦下导航期间的战斗输入。未确认时第二次 ESC 发 false，若期间又按开，在有序 false 返回后发送最新 true。协议 8 的布尔包无法标识远端独立意图的来源，并发交错最终以收到的权威状态收敛。新回合资格还依赖现有可靠有序通道、会话和可开战状态。
- `5e0967c` 在清理回合及无 Boss 的捕获两处清除全部 Boss 快照字段。客机以本轮正最大血量为 Boss 区域的显示资格。本人 HUD 和网络发送频率沿用原路径。D2 所谓每 50 ms 跟随 alpha 只见于第一轮的额外淡入；采用的本人独立血条直接写 alpha=1，原生 Tween 自己逐帧推进。未为 D2 增加生产行为。
- `a0a7259` 限定 `PausePanel` 有效 prefab 的 `按键提示_打开其他设置`，只拦键盘绑定 0 且手柄绑定 AWest 的图标。原生设备切换、页面动画、其他按键和其他场景仍走原本的方法。联机 `PausePanel.Back` 读取已由存档初始化的 `SaveManager.SettingData`，与原生 DelayShow 的设置来源一致。基线正常联机夹具实际观察到 `SaveManager.SettingData.Current` 已就绪，而 `Singleton<SettingData>.Instance.Current` 为空。生产移除了 `PausePanel.Update` 的空引用 Finalizer。`8cb3587` 在复用的 KeyTip 下次索取有效图标时恢复曾被禁用的 TransImage，覆盖离房后切换设备。

## 单项对照及统计口径

原始根目录是独立工作树的 `.cache/evidence/`。各用例保留 Unity 原始日志、截图、性能 JSON、执行输出与正式存档哈希前后清单。冻结的游戏程序集和 LiteNetLib 子模块 `aa6d03e548b8d23308905431be6f2273a5c0f363` 使用同一台 Windows 机器。测试模式使用独立存档与 4 份正式 XML 的只读共享锁。原版测试参考继承前三轮各自报告的实测条件。

普通暂停每组 6 次，主机和客机各 3 次。Start 由软件夹具写入 `InputMgr` 的真实输入入口，未使用硬件键盘到显示器仪器。首次显示取 CanvasGroup 开始变化后的软件帧尾；截图用于核对屏幕元素。菜单可操作按首页继续按钮与动态面板状态采样；权威一致取两端有可操作菜单且已确认的较晚观测。继续使用实际原生按钮，恢复计时取软件时钟恢复；实际动作可见时点仅在相应动作采样中报告。跨进程使用同机 UTC；每端帧时间使用 Stopwatch 墙钟。弱网中继固定种子，双向各 50 ms 基准、±40 ms 抖动、1% 随机丢包，加每 17 s 的 120 ms 突发丢包和 10 Mbit/s 限速。

| 定点验证 | 修改前 | 修改后 |
| --- | --- | --- |
| B1 有序 true / true / false | 两端旧 DelayShow 执行并冻结，`baseline-timers` | 两端保持运行，到期后正常离房，`b1-timers`、`final-timers` |
| B2 同一暂停状态关闭和复活 | 第三轮 `revive-off` 的 P2 残留 PauseOpen，原输入门路径见第二轮报告 | P1 / P2 各自原生击退和 Hit 致死，存活演员继续承担暂停，超过 15 s 后仍观战，原生继续后原操作者字段恢复，`b2-revive`、`final-revive` |
| C 连续 ESC | 首次菜单被本地守卫拒绝，第二次又发打开，`baseline-esc` | `c-esc` 同条件通过；`final-esc-visible` 启用真实 Back 回调后，已显示菜单可在主机确认前取消；`final-refused` 验证原 1.5 s 主机拒绝流程回收本地菜单 |
| D1 新 Epoch 首包 | Epoch 2 的 Boss 最大血量 90、旧头像、阶段 1 被客机接受，且旧 Boss 区域入画，`pre-hud` | 同样注入 Boss 缺席，首包 Boss 字段为空，首帧仅保留自己的界面，后来头像、阶段 1/5、雪花、Q 和计时入画。见 `d-hud`、`final-hud` 的截图 |
| E 设置页 | 正常联机宿主键盘入口的 `KeyTip.GetKey("0")` 抛异常；第三轮带提示适配的 `settings-visibility-off` 再现 `Back` 空引用 | 两端分别从实际菜单进入设置，键盘隐藏未绑定提示、手柄显示，原生子页进入和退出、返回首页与原生继续通过，`e-settings`、`final-settings` |

D1 的基线和候选首包都曾记录本人 `0/9`，发生在初次原生玩家数值热身期间，画面随后出现 7/9 雪花。该表现需直接对照原版正常开场。定点用例人为省略 Epoch 2 最初八次 Boss 捕获，主客机旧数据事件从该首包的 1 次变为 0 次。候选客机首个该包到首帧取样约 11 ms，当前 Boss 画面约 2.06 s 后采到，其中包括故障注入和重启中的原生资源等待。这个间隔不是无注入时的首个完整 HUD 延迟。

复活定位夹具发出 P2 首次移动时，`Prediction.Ready=false` 且 HUD 仍报死亡。本次同机软件时钟约 55.5 ms 后收到可移动和可冲刺的权威资格。P2 首次冲刺可见反馈 4.306 ms，第一次跳跃到同一画面骨骼上移约 156.0 ms，主机确认冲刺 1 次、拒绝 0 次，并记录 7.008 单位位移和 5 次开火。每项单次样本。初次移动与初次射击的独立客机可见延迟未可靠取到，不能从位移总量或主机击发计数推断。15 s 死亡规则与暂停持有时间独立，复活清理耗时见两端 `REVIVEAUDIT` 原始行。

## 构建与复现

工作树根目录执行。先按仓库说明准备冻结依赖。以下使用已核验的 Steam 安装目录 `$game`。生产与测试分别构建和冻结，跑隔离服时双方使用同一个目录中的两份 DLL。主要回归当时的候选源码冻结提交为 `a18825611f95934f1e63c8f56200b93e2a6e8ce2`。与固定起点的完整差异可用 `git diff 5425db31d4d69352480250244bf7e479780bbeaf a18825611f95934f1e63c8f56200b93e2a6e8ce2` 查看。

| 对象 | SHA256 |
| --- | --- |
| 较早候选生产 THOIFNet.dll | `5c54bcd3205a26df2e72273494c024e229181e97ce7ce27bcbb38a3b0a7e5222` |
| 较早候选验证 THOIFNet.dll | `c8513d899a1754bce089cb23be01731e0fac3bf00cb6cdff930cef8f7ce9cf38` |
| 较早候选生产 / 测试 LiteNetLib.dll | `7b73cc9d6ed739c67ffbd9168dedc6924c7a9aef826b61f82e5f11768551aa1f` |
| `ce54d66` 组合验证 THOIFNet.dll | `8bfe050a23f2bf7db9571d5466bc4dfc5753991c4efc6c8cfffe776518bf960b` |
| `8605474` 基线测试 THOIFNet.dll | `d3a677fed2d2d2cbfc32e08214ba7a32d232da3a4514d36d440154399601b115` |
| 本机游戏 Assembly-CSharp.dll | `3d75ea6939c9c939a94ca8024fae29ed31d0594e90fb52d4cbe3b3b84824a7bb` |

`review-production-build.log`、`review-test-build.log` 分别为冻结的生产、测试构建日志。两种构建各通过 3108 项协议断言，0 警告、0 错误。程序集类型检查确认生产无 `ConsolidationTest`、`ReviveAuditTest`、`FrontendTest`、`IsolatedSavePath` 或历史暂停候选。脚本在启动游戏前核对游戏程序集哈希，专项要求每端完成标记、离房标记、退出码和无未处理异常。

~~~powershell
pwsh -NoProfile -File scripts/Build.ps1 -GamePath $game
pwsh -NoProfile -File scripts/Build.ps1 -GamePath $game -Test
$frozen = (Resolve-Path .cache/evidence/candidate-test).Path
# 在其他工作树复现时，可将上一步 bin-test 的输出复制到本地冻结目录。
foreach ($case in 'timers','esc','esc-visible','refused','switch','hud','settings','basic') {
  $env:THOIFNET_CONSOLIDATION = $case
  pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Network -PublishedPlugin $frozen -TimeoutSeconds 115
}
$env:THOIFNET_CONSOLIDATION = ''
$env:THOIFNET_REVIVE_AUDIT = '1'
$env:THOIFNET_REVIVE_STRICT = '1'
$env:THOIFNET_REVIVE_PAUSE_MENU = '1'
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Network -PublishedPlugin $frozen -TimeoutSeconds 135
$env:THOIFNET_REVIVE_AUDIT = ''
$env:THOIFNET_REVIVE_STRICT = ''
$env:THOIFNET_REVIVE_PAUSE_MENU = ''
foreach ($role in 'host','client') {
  pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Network -PublishedPlugin $frozen -DisconnectRole $role -TimeoutSeconds 110
}

$env:THOIFNET_CONSOLIDATION = 'basic'
python scripts/Test-ImpairedNetwork.py --game-path $game --mode Network --jitter-ms 40 --published-plugin $frozen
$env:THOIFNET_CONSOLIDATION = ''
$env:THOIFNET_RESPONSE_TAPS = '14'
python scripts/Test-ImpairedNetwork.py --game-path $game --mode Response --jitter-ms 40 --published-plugin $frozen
$env:THOIFNET_RESPONSE_TAPS = ''
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Flow -PublishedPlugin $frozen -TimeoutSeconds 245
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Input -PublishedPlugin $frozen -TimeoutSeconds 400
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Response -PublishedPlugin $frozen -TimeoutSeconds 240

$env:THOIFNET_FRONTEND_STABILITY = '1'
$env:THOIFNET_EXIT_TRACE = '1'
$env:THOIFNET_EXIT_LATE_PAUSE = '1'
$env:THOIFNET_PAUSE_DEFERRED_CLOSE = '1'
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Frontend -PublishedPlugin $frozen -TimeoutSeconds 330
~~~

Frontend 在 `STABILITY start role=host` 后将应用焦点从隔离主机切到隔离客机并保持，直到主机打印失焦断言。第一个失焦试跑在切换场景后宿主重新得焦，原始失败在 `final-frontend`。早期 `final-switch` 以原生 `ShowDuration` 判断未显示的面板是否排程，而其 setter 对未激活对象强制写 false。修订夹具读取实际待执行尝试，保留这个失败日志。运行各组前清空上一组环境变量并使用新日志目录。

生产安装回归使用历史 0.5.5 的外部验收驱动，哈希 `1cdb1ad62ae8ca7b075d066b5d6cf932fddd60e921e637f81d2243c3f84c5c47`。`.cache/evidence/production-install.ps1` 将两份生产 DLL 与依赖放进临时目录，通过仓库 `Install.ps1` 装入两份隔离游戏副本并逐份核对目标哈希。外部驱动单独安装，提供存档界线与程序化输入。该运行不产出正式安装器。

## 体验对照

普通暂停回环和弱网各有 6 次有效开合，表中每列针对相同发起角色有 3 个样本。数值是中位数及最小–最大，单位毫秒。回环和弱网的生产逻辑候选相同。基线和候选都在 2560×1440 软件画面采样，测试器在候选额外触发原生 StartD，以检查真实 Back 与轮询输入的竞争。

| 发起端及指标 | 基线回环 | 候选回环 | 基线弱网 | 候选弱网 |
| --- | ---: | ---: | ---: | ---: |
| 主机 ESC 到首画 | 43.41（34.95–54.65） | 36.65（35.26–72.53） | 39.36（37.08–76.95） | 38.79（32.26–65.73） |
| 客机 ESC 到首画 | 33.38（28.62–42.28） | 34.35（28.74–44.70） | 34.77（29.26–57.36） | 32.21（22.96–37.49） |
| 主机菜单可操作 | 108.73（106.34–118.34） | 111.10（110.35–118.87） | 109.19（108.74–110.38） | 115.42（111.01–115.90） |
| 客机菜单可操作 | 35.90（29.62–44.79） | 35.35（29.75–44.70） | 35.77（30.26–58.36） | 32.72（23.97–40.00） |
| 主机发起至双方可操作且确认 | 116.38（115.81–126.62） | 119.29（118.65–126.42） | 117.92（116.89–230.06） | 123.97（118.33–182.59） |
| 客机发起至双方可操作且确认 | 130.81（122.78–132.31） | 125.38（109.87–125.59） | 193.75（188.72–195.40） | 176.80（167.14–196.76） |
| 主机继续至双方时钟恢复 | 14.93（9.83–42.52） | 11.54（8.05–66.87） | 71.15（46.03–85.80） | 82.53（52.46–108.86） |
| 客机继续至双方时钟恢复 | 25.75（19.90–30.12） | 29.45（24.89–34.87） | 145.67（105.24–190.27） | 114.64（88.49–168.50） |
| 客机继续至本地菜单完全退场且已确认 | 210.27（209.93–211.13） | 211.67（210.63–215.90） | 215.44（210.81–216.73） | 213.11（210.02–213.87） |

两组弱网主持端实际平均注入分别约 51.32 和 51.05 ms，客端约 48.63 和 49.56 ms。客机报告平均 RTT 124.17 和 129.48 ms。候选的弱网首画没有增加一次 RTT，样本范围有重叠，无法据此声称更快。客机可见菜单、原生按键可操作和主机战斗时钟属于三个独立时点。候选会在确认前继续呈现主机的战斗画面，也会在确认恢复前维持暂停时钟。未单独采集本地继续动画的第一帧和普通战斗继续后的第一个物理输入，表中完全退场和时钟恢复是两个可重测的软件指标。

| 普通暂停段帧时间 | 基线回环 | 候选回环 | 基线弱网 | 候选弱网 |
| --- | ---: | ---: | ---: | ---: |
| 主机样本 / P95 / P99 / 超 50 ms | 1016 / 17.50 / 31.83 / 7 | 963 / 15.36 / 25.48 / 7 | 1037 / 14.11 / 25.23 / 6 | 1052 / 13.81 / 28.31 / 7 |
| 客机样本 / P95 / P99 / 超 50 ms | 1464 / 14.95 / 24.71 / 3 | 1401 / 15.13 / 25.19 / 3 | 1464 / 14.77 / 24.77 / 3 | 1525 / 11.79 / 21.26 / 3 |
| 客机预测纠正次数 / 最大世界单位 | 32 / 0.722 | 36 / 0.749 | 37 / 1.008 | 35 / 0.767 |

此处为每次运行当前回合的有效帧。回环客机 P95/P99 小幅上升，弱网主机 P99 也有波动。样本涵盖游戏渲染、场景与系统调度，无法将变化归因到补丁。回环 100 次 Response 在 `ce54d66` 组合构建通过，主机接收 101 次冲刺和 1 次飞行、拒绝 0 次，208 条边沿获确认。客机软件反馈 P95 6.765 ms，动作段墙钟 P95/P99 为 9.90/11.45 ms，27 帧超过 50 ms。该用例触发真实主机动作、局域网回环和客机预测。

弱网 Response 的 14 次短冲刺对照各跑两次。基线和候选各有一次通过和一次失败，主机四次均接受 15 次冲刺（含一次预热长冲刺）和 1 次飞行，拒绝 0，36 条输入边沿获确认。失败组各提交 16 个可见冲刺姿态，预热编号 0 多出一条。追加边沿探针在基线失败中记录第 3 号边沿帧已经绘制冲刺，而主机随后判为 Fly。第 5 号才是真正的预热长冲刺。候选首次失败使用的夹具尚未记录边沿编号，无法确认该次额外帧的输入身份。候选复测没有第 3 号的可见冲刺姿态，15 条姿态通过。保持原有失败门槛与生产预测。

| 弱网动作样本 | 基线首跑通过 | 基线追加探针失败 | 候选首次失败 | 候选追加探针通过 |
| --- | ---: | ---: | ---: | ---: |
| 可见冲刺姿态数 | 15 | 16 | 16 | 15 |
| 客机软件反馈 P95，ms | 5.565 | 6.799 | 未保存 | 11.422 |
| 客机输入边沿平均确认，ms | 157.83 | 175.48 | 未保存 | 211.56 |
| 客机预测纠正次数 / 最大世界单位 | 258 / 3.962 | 265 / 4.087 | 未保存 | 240 / 5.713 |
| 客机墙钟 P95/P99，ms 和超过 50 ms 次数 | 10.21 / 19.96 / 14 | 未保存 | 未保存 | 10.48 / 20.13 / 16 |
| 主机墙钟 P95/P99，ms 和超过 50 ms 次数 | 11.59 / 19.56 / 11 | 11.42 / 19.41 / 10 | 11.33 / 17.82 / 10 | 13.83 / 21.49 / 12 |

每端分别在对应场景执行 4,849 / 4,418 个有效客机帧（通过组），两组可见冲刺命令各有 15 个样本。夹具的预热包含一次空中飞行。弱网注入的包顺序和延迟受实际主线程调度影响。候选有更长的输入确认和一次较大的位置纠正，无法从这组样本证明弱网动作有延迟改善，也无法把旧的飞行误显归因于暂停修改。保留 `baseline-weak-response`、`review-weak-response`、`baseline-response-retry`、`response-retry`。边沿对应关系在 `client/dash-poses.json` 和 `client/response.json`。

## 组合验证与剩余边界

| 套件 | 实际结果与原始位置 |
| --- | --- |
| 安装后的生产候选 | `installed-review`。用仓库 Install.ps1 装入两份隔离游戏副本，通过选关、配装、四个战斗 Epoch、暂停、两次重启、退战、同房重进与离房。两端验证实际 DLL 指纹、记录进程退出码和各自完成矩阵。安装和执行均未触及正式游戏目录的插件。 |
| Frontend | `review-frontend` 两边通过。包括实测主机失焦、客机请求、主客机原生按钮各一次重启、退战后旧 true 包拒绝、同房重进和重建房间。650 ms 原生关闭任务跨重启/退战的用例通过。主机与客机都到 Epoch 4。 |
| 排程后立刻重启 | `review-switch` 通过。主机读到实际待执行尝试，在原生 Show 650 ms 未触发时重启，到期限后两端均保持时间尺度 1 且无旧菜单。 |
| 两向暂停中断线 | `final-disconnect-host`、`final-disconnect-client`。实际终止指定进程，存活端通过主菜单、暂停标志、时钟、原生 HUD、视觉树与存档引用恢复断言。驱动明确区分注入端与存活端退出码。 |
| Flow、既有 Input、回环 Response | `final-flow` 五个 Boss 阶段、独立血量和技能资格、观战、全灭、重载、警告、音乐暂停与恢复。客机有 1920×1080 和 2560×1440 HUD 截图。`final-input` 七种武器方向及动作通过。`final-response` 100 次短冲刺全过。 |
| 生产与测试边界 | `installed-review/installed-dll-hashes.json` 及角色各自 `result.json`。加载器启动的原生缺图 `解锁强度点.png` 和 DOTween Safe Mode 诊断保留。没有再次依赖吞掉 PausePanel.Update 的异常来获得通过。 |

正式历史核验使用 `git diff --exit-code a486a64 -- docs/test-results/0.5.5 src/THOIFNet/Protocol.cs Directory.Build.props`，v0.5.5 标签仍解析到 `5fd0555866b7ce4626801567a7c78f6c3ec4d6bf`。各轮失败同样保留正式存档哈希核验。开发环境、玩家本机、真实远程分别记录。

时序仍有未覆盖的交错。现有协议在同一连接靠有序控制包和回合状态判断，无法从同一个布尔值还原两个用户的意图编号。同帧双方相反意图、真实 Wi-Fi 丢包组合和多个连续短间隔 ESC 需要实机试玩。主机合法 DelayHide 发出后的独立原生 BattlePanel 帧任务仍由原生 HUD 生命周期处理，本轮的取消样本覆盖在 PausePanel 回调尚未派发时切换。原版独立运行的设置键缺失属于原游戏已知异常，本轮补丁作用域为合作暂停面板。

### 最新候选和追加探针

`accept-settings` 两端都经过暂停、键盘设置、手柄提示、原生子页进入和关闭、返回和继续。离房时两端都没有可继续观测的旧提示实例，复用时恢复提示属于代码核对范围。早期 `review-settings` 将键盘下所有匹配对象不激活判成失败。`settings-retry` 记录了原生 `OtherSettingPanel.UpdateSelected1` 指针回调越界。`device-settings` 记录了客机设置期间对端等继续超时。最终夹具保留原始失败并同步设备切换的光标、Raycaster 和控制器回调。实际实体设备切换是否也能触发指针越界待试玩。

复活后主机进入和退出恢复作用域的间隔分别为 P2 0.541 ms、P1 0.406 ms，两组均在继续后的同一游戏帧。这段时间不含 15 秒规则、约 0.6 s 的暂停持有以及网络和画面调度。`transition-final` 定点复现重启后 P1 死亡，Ambient 已正确为 P2，但此时 P2 的 `Player.CanOpenPause=false`，个人冷却为 -12.15 s 且全局操作门为真。房主的原生 ESC 无法开页，客机通过实际 ESC 发出的请求可以开页，因为远端请求没有走房主 Player.Update 的静态许可判断。同次用例的客机已退战到 Boss 页，夹具等待主机观察满 15 s 以前先超时。

`4ca94ba039bce1477fbd8352c2be4b0f17015b36` 在 P2 原有的入场解除操作限制的位置同时设置该演员暂停许可。原生 `Player.Free` 同时释放操作并设置 CanOpenPause。补丁在 P2 作用域内只补暂停字段，主机全局操作门及网络协议保持原来归属。

| 最新候选及追加探针 | SHA256 |
| --- | --- |
| `db61c9e` 生产 THOIFNet.dll | `f19c1e4113085f9c62635d18728f44cbb162a08e664de4e358134184592744aa` |
| `db61c9e` 测试 THOIFNet.dll | `7ad68e030ae5e5763d48b80517bb7dd1451a42cdde39fce44ba55405b3c42c8a` |
| `db61c9e` 生产 / 测试 LiteNetLib.dll | `fae78dbbf604c7bad7359a2f766a8319dca7ed25aea95ee7f863a4dd746c79bf` |
| `0da66e9` 设置测试 THOIFNet.dll | `70ea2cbdee3f51bb7704643e42c5ac381b8e0ee52dfdccaf274073255f2576df` |
| `8d64401` 加边沿的候选 Response THOIFNet.dll | `a772d27bc41b4e8e6d78ef5c24555b83c0c2fc0ac5246ff2c50062638d822f27` |
| `8605474` 加同样边沿探针的基线 THOIFNet.dll | `f8147e3a841e45c12c563ecb09ad7d519d0b6b8e87330a8589877ec859ace19d` |

`candidate-production-build.log` 与 `candidate-test-build.log` 各通过 3108 项协议断言，0 警告、0 错误。最后源码的完整差异使用 `git diff 5425db31d4d69352480250244bf7e479780bbeaf 4ca94ba039bce1477fbd8352c2be4b0f17015b36`。普通时延样本和 Frontend 使用表中较早冻结的候选，最新生产相对该冻结的行为变更限于 P2 的入场暂停许可。逐组结果使用各自的可核对构建。

~~~powershell
$env:THOIFNET_CONSOLIDATION = 'revive-transition'
$frozen = (Resolve-Path .cache/evidence/candidate-test).Path
pwsh -NoProfile -File scripts/Test-Game.ps1 -GamePath $game -Mode Network -PublishedPlugin $frozen -TimeoutSeconds 150
~~~

最新 `candidate-transition` 通过。两次均由主机通过 InputMgr 的 Start 边沿打开原生暂停菜单。第一回合 P2 击退致死，原生按钮重启。下一回合 P1 击退致死，P2 在操作门为真且 CanOpenPause 为真时替房主执行原生 ESC 检查，再用原生退出返回 Boss 页。两次切换后，旧 Player 已销毁，等待超过原 15 s 时点，旧 actor 仍保持死亡，两端暂停菜单关闭、时钟为 1。测试过程中原生 DOTween Safe Mode 仍捕获了一次重启时失效 Transform 的异常，失败和通过组都保留了该栈，未纳入已修复范围。

最新生产通过仓库安装脚本装入短路径 `.cache/p` 的两份隔离副本，安装后哈希与冻结生产文件一致。两端走完四个战斗 Epoch、原生暂停、两次重启、退战、同房重进和离房，`host/result.json` 和 `guest/result.json` 均通过，未报告战斗异常。初次两次长路径安装留在 `.cache/evidence/installed-candidate` 和 `.cache/evidence/installed-candidate-retry`，均在开房前因 AssetBundle 读取失败导致原生 CompassPanel 试图实例化空 prefab。对第二次失败记录的八个资源，长安装根下绝对路径均超过 259 字符。相同生产 DLL 和相同外部驱动的短路径运行缩至 228–235 字符，相关加载异常消失。原游戏的历史启动缺图诊断仍保留。测试脚本输出见 `candidate-production-short-root.log`。

41 组隔离开发运行与 4 组生产安装运行保存了写入锁保护的四份正式 XML 名单及前后 SHA256，其中包含失败运行。逐组比对的文件数与哈希完全一致。正式证据与固定版本标签另行核验。

## 结论

**建议进入正式合并审查。** 已复现并修复旧暂停回调重新冻结、暂停状态写错角色、重启后 P2 的暂停许可遗漏、待确认 ESC 重发打开、新回合 Boss HUD 显示旧字段，以及联机设置页的两个确定故障。冻结源码为 `4ca94ba039bce1477fbd8352c2be4b0f17015b36`。该候选适合按下列清单试玩。

普通暂停的本地首画保留原来的速度量级。客机弱网首画中位数为 32.21 ms，基线为 34.77 ms。主机确认后才提交一致战斗时钟，弱网客机发起后双方确认中位数为 176.80 ms。短窗口内可能看到菜单叠在运行中的画面上，重按 ESC 可以撤回。本轮未证明弱网动作更快，候选弱网通过组有更慢的冲刺软件反馈和更大的一次位置纠正。既有空中输入间歇误显、旧原生 Tween 警告和长路径加载问题均已保留证据。

正式合并前的玩家验收范围包括：

- 本机使用实际键盘、鼠标和实体手柄切换设置、子页与返回，在暂停及离房后验证原版设备行为。专项观察指针越界和输入卡死。
- 真实远程双机分别发起暂停和继续，同时或反向按 ESC，中途重启与退战，感受菜单动画、BGM、声音和战斗状态何时恢复。
- 两边分别在自然弹幕中阵亡，复活到期时保持暂停，随后操作首次移动、射击、跳跃和冲刺。记录显示器上的动作首帧、配装、Boss 与实际设备。现有软件数据缺少首次移动和射击的独立客机可见时延。
- 在 Wi-Fi 或公网抖动下复测飞行首帧的预测回滚、拉回幅度和音画一致性，记录双方性能 JSON。另核对原版正常冷开场的本人 0/9 过渡，以及更换 Boss 时的冷资源和画面。
