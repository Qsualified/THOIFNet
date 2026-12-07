# 联机原生逻辑复用调查报告（0.5.3）

本报告回答一个问题：**当前联机实现能否复用更多原生游戏逻辑，从而减少 bug？**

结论来自源码对照、运行时实测和两轮原型验证，不是纸面推演。原型代码已回滚，结论保留在此。

## 一、核心发现：客机没有 Player 组件

实测（`DIAG-PLAYER`，隔离模式双开）：

| 角色 | `Player.Instance` | 场景内 `Player` 数量 |
|---|---|---|
| 主机 | set | 2 |
| 客机 | **null** | **0** |

客机走的是纯副本路线（`WorldReplication`），场景里根本没有 `Player` 对象。

这一条决定了全部复用方案的上限：**任何解引用 `Player.Instance` 的原生方法在客机都不可直接调用**。当前手写替代的根源就在这里，不是设计选择，而是客观约束。

## 二、手写替代点清单

| # | 手写实现 | 位置 | 行数 | 原生对应 | 实测可复用性 |
|---|---|---|---:|---|---|
| 1 | `CoopGuestPauseDelayShow` | `ClientPresentation.cs:258` | ~35 | `PausePanel.DelayShow` | **不可复用**（原型 A 实测） |
| 2 | `CoopGuestPauseDelayHide` | `ClientPresentation.cs:313` | ~18 | `PausePanel.DelayHide` | 未单独验证，同 #1 的约束 |
| 3 | `Revive()` 手工清门控 | `CoopSession.cs:187` | ~45 | `Player.GZZY()` | **不可直接复用**（原型 B 分析） |
| 4 | 自建血量条 Canvas | `BattleHud.cs:167` | ~30 | `BattlePanel.PlayerHPParent` | **部分可用**（布局需重做） |
| 5 | `Reload()` 手工重建 | `CoopSession.cs:79` | ~28 | `BattleManager.ReStart()`/`Again()` | **不可复用**（依赖单机流程） |

## 三、原型 A：transpiler 复用原生 DelayShow（已实测，结论：不采纳）

### 做法

原生 `PausePanel.DelayShow` 只有 2 处 `Player.Instance` 依赖：

- `Player.Instance.CanOpenPauseTime > 0f`（方法守卫）
- `Player.Instance.PauseOpen = true`（状态通知）

用 transpiler 把这两处三指令序列（`ldsfld Instance` + `ldfld/stfld member`）替换为常量 / Nop，其余原生代码原样执行。

### 实测过程与结果

| 迭代 | 结果 | 原因 |
|---|---|---|
| 第 1 次 | `IL Compile Error` | 只替换 `ldfld` 保留 `ldsfld`，栈失衡 |
| 第 2 次 | `AccessTools.Property: Could not find property` | `Player.Instance` 是**静态字段**（`Player.cs:623`），不是属性 |
| 第 3 次 | 编译运行，但断言「无放弃按钮」失败 | 原生 `DelayShow` **不自包含**：`结束按钮.SetActive` 与 X/Egg 设置在 `Show()` 里 |
| 第 4 次 | 断言全过，但 `PausePanel.Update` 抛 NRE | 跳过 `Show()` 导致 `ReStartBtn`/`PracticePageAnim` 未初始化，回主菜单后原生 `Update` 空引用 |

### 结论

**不采纳。** 原生 `DelayShow` 依赖 `Show()` 完成的前置初始化。要真正复用，必须连 `Show()` 一起接管，而 `Show()` 的守卫链（`CantOpenOther`、`ExistFrame`、`CanOpenPauseTime`、多面板检查）同样依赖 `Player.Instance`，transpiler 规模会显著扩大，且改的是原版最核心的 UI 流程。

**代价对比**：手写 35 行 vs transpiler 约 60 行 + 更高耦合。手写版更可控。

**但有一个有价值的中间结论**：原生 `DelayShow` 的按钮/文案/练习页逻辑全部正确，手写版容易漏（0.5.2 就漏了 `InitPracticePage` 导致放弃缎带）。所以手写版应**逐行对照原生**，这次已经补全。

## 四、原型 B：反射调用 Player.GZZY()（已分析，结论：不采纳）

### 做法

`GZZY()` 是 `private async void`，反射可取。理论上用它替代 `Revive()` 的手工门控清理。

### 分析结果

`GZZY()` 不是独立的重生方法，它假设死亡路径已完成前置状态：

- 依赖 `Die = true`、`CanOparte = false`、射击状态已退出
- 读取 `Data.复活次数` 并递增
- 播放原生复活特效、`Task.Delay` 等待动画
- 两个调用方（`Player.cs:3041`、`5230`）都以道具状态为前提：`BuffContainer` 的 `GZZY` 或 `蓬莱之药 > 0 && MaxLevel > 1`

联机会话不设置这些道具状态。要驱动它，必须合成整套前置条件（临时置 `BattleManager.GZZY`、伪造 `Miss`、模拟道具持有），**耦合度高于手工清单**。

### 结论

**不采纳**，但保留一条建议：`Revive()` 的手工序列应持续对照 `GZZY()` 维护。0.5.1 的「复活后操控粘手」正是因为漏了 `历史阻力` 的语义。

## 五、原型 C：客机保留 Player 组件（未做，前提已被推翻）

原计划验证「客机保留 `Player` 组件但禁用 `Update`」，让原生路径可用。

**实测已推翻该前提**：客机场景内 `Player` 数量为 **0**。不是「禁用了」，而是**根本没有实例化**——客机角色是 `WorldReplication` 从主机 `Spawn` 数据重建的纯渲染副本，不含任何原生游戏逻辑组件。

要让客机拥有 `Player`，等于让客机运行完整战斗模拟，这是架构级改动（相当于改成状态同步），不在本轮范围，也不符合当前「主机权威 + 客机表现」的设计。

## 六、可复用的部分（建议下版考虑）

### 6.1 血量条挂载（中价值，低风险）

原生 `BattlePanel : PanelBase` 的 `FadeOut` 会 `gameObject.SetActive(false)`，原生血量条因此随面板显隐。实测原生 Canvas 排序全为 **0**，自建 Canvas 曾设为 100（盖住菜单）。

当前已改为 `sortingOrder=-1`（低于原生），效果正确且改动最小。若未来要彻底消除自建 Canvas，可改为 `BattlePanel` 子节点，但需重做布局。

### 6.2 原生 Update 的防御（已做）

`PausePanel.Update` 在面板被会话遗留时会解引用空的 inspector 引用。已加 `Finalizer` 吞掉该 NRE——这是对原生代码的**最小侵入式加固**，可推广到其他原生 `Update`。

## 七、分级建议

| 优先级 | 项 | 理由 |
|---|---|---|
| **高** | 手写版持续逐行对照原生实现 | 0.5.2 漏 `InitPracticePage` 就是漏对照；这是当前最高性价比的防 bug 手段 |
| **高** | 对原生 `Update` 类补丁加 NRE 兜底 | 会话遗留对象的空引用是高频故障源，成本极低 |
| **中** | 血量条改为 `BattlePanel` 子节点 | 彻底消除层级问题，但需重做布局，收益有限 |
| **不建议** | transpiler 复用 `DelayShow`/`Show` | 原型实测：耦合更高、代码更多、改核心 UI 流程 |
| **不建议** | 反射复用 `GZZY` | 需合成整套道具与死亡前置状态，耦合高于手工清单 |
| **不建议** | 客机保留 `Player` 组件 | 实测客机无 `Player` 实例；实现它等于改成状态同步，架构级改动 |

## 八、对「减少 bug」的最终判断

**复用原生逻辑不能普遍减少 bug。** 原因是客机缺少 `Player` 实例这一客观约束，使原生逻辑天然不可用；强行复用要付的耦合代价高于手写。

真正能减少 bug 的是三件事，且都已在做：

1. **手写时逐行对照原生**（防止漏步骤，如 `InitPracticePage`）
2. **给每个接管的原生方法补异常兜底**（防止一处抛错冻结整个会话）
3. **为每个 bug 加可复现断言**（防止修了又退）

第 3 点本轮已建立：双开断言从 18 项增至 23 项，且 5 个新 bug 各有对应检查。
