# THOIFNet 文档索引

本目录是 THOIFNet 的文档区。**入口先看根 [README.md](../README.md)**（玩家安装与使用）与根 [CHANGELOG.md](../CHANGELOG.md)（版本变更）。本文件只做导航与归档政策，不重复 README 的安装步骤，也不重复 CHANGELOG 的逐版本变更。

## 一、权威记录

- [README.md](../README.md)：玩家可见的功能、兼容性、安装与联机流程。手工维护，无生成器。
- [CHANGELOG.md](../CHANGELOG.md)：逐版本变更。每个版本迭代在同一轮追加，不在本目录另建同题文档。
- [PROGRESS.md](PROGRESS.md)：版本表与问题表，固定表头；开发侧检查、用户本机试玩、用户远程试玩分列。**交付前的版本、最终 DLL SHA256 与证据链接以该文件为准。**
- [VALIDATION.md](VALIDATION.md)：验证范围与历史验证索引。
- [勇者模式迁移计划与验收](THOIFNet-Hero-Coop-Migration-Plan.md)：本体范围、分阶段开发证据及发布验收。

## 二、长期保留的技术文档

- [DESIGN.md](DESIGN.md)：实现说明与模块边界。
- [NETWORK.md](NETWORK.md) 说明 **v2.0.9 正式版 · 协议 39** 的联机变化、手账房间、接入方式与首营地图仪。
- [NATIVE-REUSE-1.1.0.md](NATIVE-REUSE-1.1.0.md) 记录原版图鉴手账、暂停选项与首营切换，以及早期原型观察。
- [EQUIPMENT.md](EQUIPMENT.md)：装备与配装实现。
- [../THIRD_PARTY.md](../THIRD_PARTY.md)：第三方组件与许可。

## 三、已验证证据

当前证据保留本地入口，历史证据使用固定归档链接，只包含文件名、哈希与检查结果，不分发私人存档或反编译的游戏源码。

- [2.0.9 双端实机及模拟弱网](test-results/2.0.9/extended.json)覆盖 32 项定向检查。见[测试精简与 CI 范围](VALIDATION.md)。
- [2.0.9 地图仪失败与等待](COMPATIBILITY-2.0.9.md)说明自爆后两端的画面、房主的选择和边界条件，附[构建记录](test-results/2.0.9/build.json)和[定向验证](test-results/2.0.9/verification.json)。
- [2.0.8 河童工厂](COMPATIBILITY-2.0.8.md)说明自爆判负、重试与复活的区别，以及双轨镜头和炮管朝向，附[构建记录](test-results/2.0.8/build.json)和[定向验证](test-results/2.0.8/verification.json)。
- [2.0.7 营地互动与选牌字体](COMPATIBILITY-2.0.7.md)记录个人镜头、商店问候和餐车动画，附[构建记录](test-results/2.0.7/build.json)和[隔离双开结果](test-results/2.0.7/verification.json)。
- [2.0.6 战斗视角、个人表现与通关](COMPATIBILITY-2.0.6.md)记录八项整局反馈，附[构建记录](test-results/2.0.6/build.json)和[隔离双开结果](test-results/2.0.6/verification.json)。
- [2.0.5 原版行为对照](COMPATIBILITY-2.0.5.md)记录营地按键和回血、加载页、魔理沙激光与离房处理，附[构建记录](test-results/2.0.5/build.json)和[隔离双开结果](test-results/2.0.5/verification.json)。
- [2.0.4 首营和战斗复核](COMPATIBILITY-2.0.4.md)记录客机抖动、音乐、角色接管、复活与重试，附[构建记录](test-results/2.0.4/build.json)和[隔离双开结果](test-results/2.0.4/verification.json)。
- [2.0.3 双端接入范围](COMPATIBILITY-2.0.3.md)列出营地、勇者、地图仪及回退条件，附[构建记录](test-results/2.0.3/build.json)和[隔离双开结果](test-results/2.0.3/verification.json)。
- [2.0.2 双开问题修复](COMPATIBILITY-2.0.2.md)逐项说明两端镜头、引力、玩家碰撞、营地冲刺和加载页的处理，附[构建与离线检查记录](test-results/2.0.2/build.json)。
- [2.0.1 稳定性复核](COMPATIBILITY-2.0.1.md)对照了 1.2.5 和 2.0.0，附[构建记录](test-results/2.0.1/build.json)、[5001 受击与复活](test-results/2.0.1/5001-recheck.json)和[勇者符卡与 5002 重连](test-results/2.0.1/hero-effects-recovery.json)。
- [2.0.0 双端战斗兼容性](COMPATIBILITY-2.0.0.md)记录首次发布的路线及回退条件。
- [1.2.5 优化方案](PLAN-1.2.5.md)和[游戏 1.0.99 适配与实测](COMPATIBILITY-1.2.5.md)记录决策依据、实验条件与局限。另见[构建](test-results/1.2.5/build.json)、[实验](test-results/1.2.5/experiments.json)和[回归验证](test-results/1.2.5/verification.json)。
- [1.0.91 → 1.0.96 → 1.0.98 → 1.0.99 对比与 v1.2.4 兼容性复查](COMPATIBILITY-1.2.4.md)
- [v1.2.3 本体兼容性报告](COMPATIBILITY-1.2.3.md)涵盖跳跃、存档、暂停和勇者关卡。另见[构建记录](test-results/1.2.3/build.json)与[验证记录](test-results/1.2.3/verification.json)。
- v1.2.1（协议 29）的[构建记录](test-results/1.2.1/build.json)和[本机验证与未测项](test-results/1.2.1/verification.json)。
- v1.2.0（协议 26）最终构建、发布闸门与性能对照。 [构建与溯源](test-results/1.2.0/build.json) · [实机回归与存档核对](test-results/1.2.0/verification.json)
- v1.1.0（协议 25）发布构建与验证。 [构建与溯源](test-results/1.1.0/build.json) · [实机回归与存档核对](test-results/1.1.0/verification.json)
- v1.0.4（协议 24）正式发布，开发验证按原构建记录。 [构建与指纹](test-results/1.0.4/build.json) · [隔离双端与离线安装](test-results/1.0.4/verification.json)
- v1.0.0（协议 20）正式版的[构建与验收](test-results/1.0.0/build.json)，含协议 19 候选包的独立历史记录。 正式发布（历史版本） · 原始证据归档（历史归档）
- 历史发布：[v0.5.5 构建与版本核验](test-results/0.5.5/build.json)
- PR #4 稳定性集中修复：[总审](STABILITY-ROUND.md)、[同构建收尾证据](test-results/stability-round/pr4-follow-up.json)、[首轮证据](test-results/stability-round/summary.json)
- NET-LIFE-001 独立断线修复：[修复说明](FIX-NET-LIFE-001.md)、[证据汇总](test-results/net-life-001-master/summary.json)、原始证据包（早期历史记录）
- 原生逻辑复用调查（含两轮原型实测）：[NATIVE-REUSE-0.5.3.md](NATIVE-REUSE-0.5.3.md)

证据的验证边界以对应文档为准。定点检查、程序化断言与隔离双开不能替代真实本机试玩或真实远程验收。

## 四、未合并实验的固定证据

以下内容**未合并、未发布**，不属于任何交付版本；文件已不在当前工作树，需按固定提交查看，不要用分支名代替提交哈希。

- PR #2 客机原生 Player 复用实验（提交 `2d2d8cb4420ffc5bed69495035e4c01bc1e258ef`）：
  - Phase 0 + Phase 1 审查（未合并历史实验记录）
  - Phase 1 补充验证（未合并历史实验记录）
  - 原始实验记录：Phase 0（未合并历史实验记录）、Phase 1（未合并历史实验记录）
  - 构建证据：test-results/client-player-pr-review（未合并历史实验记录）

## 五、归档政策

**归档对象**：整理后不再长期维护的历史版本记录（`VALIDATION-*`、`PLAYTEST-*`、`RELEASE-*`、各类 `*-CHECKLIST-*`、`PLAN-*`）与大体量原始材料（日志、截图、压缩包、逐轮 test-results）。

**规则**

1. 删除任何历史文件或大体量原始材料前，先确认它已在归档中完整可读；未归档内容不得删除。
2. 历史验证结论不得改写、合并或回改。已交付版本当时的失败、未通过和待验证结论原样保留，即使后续版本已修复。
3. 指向归档内容的链接一律使用**固定提交**或**归档标签**的完整 URL，不用分支名，避免分支移动或删除后失效。
4. 归档只新增，不覆盖。需要更正时追加新说明，不修改已归档文本。
5. 原始材料体积较大时，归档保留原始文件，工作树只保留索引与摘要。

**当前归档**

- 协议 19 的全量航线截图压缩包保留为三段，可按 SHA256 还原。 分段清单（历史归档）
- 旧分支与临时工作树的提交由归档标签保留。 提交索引（历史归档）

- v1.0.0 的三份原始压缩包及五份截图由注释标签 `archive/v1.0.0-evidence-2026-11-24`（历史归档） 保留。
- PR #2 的审查与原始证据由注释标签 `archive/client-native-player-review-2026-11-19`（历史归档） 固定在 `2d2d8cb4420ffc5bed69495035e4c01bc1e258ef`。

- 归档提交：`0b963cb4cd93e1b19634407c8369b0e9192d132b`（查看归档目录（早期历史记录））
- 固定提交：`0b963cb4cd93e1b19634407c8369b0e9192d132b`（早期历史记录）（标签指向同一提交，2026-11-19，香港时间）
- 归档清单：ARCHIVE-manifest.json：记录整理前 `docs/` 下全部 412 个受跟踪文件（共 78,738,643 字节）的原始 Git blob 字节数与 SHA256，并记录归档标签对象、标签所指向的提交与 tag ruleset。校验某个归档文件是否被改动，以该清单的 SHA256 为准。

**已归档内容如何引用**

- 单份历史记录：`https://github.com/Qsualified/THOIFNet/blob/<固定提交>/docs/<文件名>`
- 整棵证据目录：`https://github.com/Qsualified/THOIFNet/tree/<固定提交>/docs/test-results/<版本>`

优先引用整棵证据目录，而不是目录内的单个原始文件；原始文件的相对链接在整理后会失效，固定提交的目录链接不会。

## 六、本目录文件的维护约定

- 新增版本明细：写 `../CHANGELOG.md` 与 `PROGRESS.md`，不在本目录为每个版本新建独立文档。
- 新增详细报告：仅用于重大故障或实验；同一主题只保留一个权威入口，后续进展追加到该入口。
- 新增历史验证记录：按 `VALIDATION-<版本>.md` 另建新文件，不覆盖旧文件。
- 本索引自身只做导航；发现与 `README.md`、`CHANGELOG.md`、`PROGRESS.md` 冲突时，以那三份为准并修正本索引。
