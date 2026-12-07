# NET-LIFE-001：master 独立断线修复

2026-11-18（香港）。分支 `fix/net-life-001` 从 `origin/master@c72a309` 创建，只移植 `e8c4754` 的实际生产修复和必要验证，不携带 Phase 0/1 的提交历史、审计类型或 Player 原型。

生产差异严格只有一行，位于 `WorldReplication.Update`：

```diff
- if(!session.InBattle) return;
+ if(!session.InBattle || !session.Connected) return;
```

断线回调清空 peer 后，退房协程仍可能等待一帧，原来的 LateUpdate 会继续调用依赖 peer 的广播。复用已有 Connected 门控在入口停止 World 更新；peer 变更由主线程 PollEvents 分派，World.Update 内没有 yield。连通状态和原清理流程不变，无新状态、补丁、catch、静默回退或协议改动。

必要测试只移植已验收的 Plugin.NetworkTest 收尾与断线断言，全部在既有 `#if THOIFNET_TEST` 内。局部 session 防止 Flow 的 yield 后可变 network 字段被置空；断线模式显式验证离房状态、包含 inactive 的 visuals 清理、存档引用、HUD 和时钟。默认 DLL 不含测试开关、任何 Phase 0/1 类型或原型标记。

| 本次独立 master 构建验证 | 实际结果 |
|---|---|
| 默认 / 测试构建 | 各 3108 assertions，0 警告、0 错误 |
| 终止客机 | 核对隔离目录和 PID 后实际注入；存活主机 DISCONNECT CLEANUP PASS 并回主菜单 |
| 终止主机 | 同上；存活客机 DISCONNECT CLEANUP PASS 并回主菜单 |
| 正常退出 / Frontend | exit 0；host 38 / client 24 项，重启与离房完成 |
| Flow | exit 0；host 17 / client 58 项，FLOWTEST COMPLETE、client passed=True、双方 cleanup completed |
| 断线错误 / 正式存档 | 四轮无 World/Network handler/ExitRoom 错误；四轮各四份正式存档前后哈希一致 |
| 实验隔离 / 源码稳定 | 无 Replica* / PLAYERSHELL 运行标记，测试期间源码哈希一致；实验提交均非本分支祖先 |

两次故障注入的脚本 exit 1 原样保留，因为被终止端无法输出普通快照完成标记；按存活端专用清理断言判定，未伪报为正常退出。原生缺图 InvalidKeyException 完整保留，未宣称修复。

默认 DLL SHA256：`fbd3c238e7872d693a8b573cc817076bbe87062e4c809acb43b4d106995d5e26`。测试 DLL SHA256：`796c556c3eb5857e9db53e46ec5b91ad922ca444adb6baaf4b0038730b1f1a98`。未安装、打包或发布正式版本；用户真实本机及远程试玩待验证。

[总审结果、命令与失败说明](test-results/net-life-001-master/summary.json)；[原始证据压缩包](test-results/net-life-001-master/validation-raw.zip) 内含 42 份日志/元数据及逐文件 SHA256 manifest。没有私人存档内容或游戏反编译源码。

原修复与旧故障证据继续保存在 e8c4754（未合并历史实验记录） 及 Phase 0 原始故障日志（未合并历史实验记录），不复制进本 PR 的文件列表。

总审结论：**可合并此独立生产修复**。静态检查与上述程序化回归未发现阻塞项；不是外部独立评审或全场景游玩验收。实验分支不随之合并，本轮不开始 Phase 2。

审查修订：修正进度文档的问题行归属，移回问题表，并验证本次版本行 9 列、问题行 8 列及其位置正确。该修订仅改文档，源码和已测 DLL 均未变化；未因此重复游戏验证。
