---
name: ninja3-activity-debug
description: Diagnose and verify Ninja3Assistant activity navigation, combat recognition, MuMu live issues, and dist deployments in the mumu-sflow repository. Use for real-frame ninja, card, shop, obstacle, squad, invitation, or scheduler regressions.
---

# Ninja3Assistant 活动排障

先读仓库 AGENTS.md、CONTRIBUTING.md 和 docs/ACTIVITY_DEBUGGING.md。用托盘会话确认实例名、MuMu index、Worker 路径及实际启动参数。不要从 UI 开关推断旧进程已应用变更。检查任务登记和导航目的地两层，区分未登记、运行中失去页面、误入其他活动，以及弹窗拦住退出。保留未完成状态。没有可验证的退出控件时，不盲点、不把异常记作完成。

用 MuMu SDK 只读截图和 Worker 日志定位实际卡点，输入只交给一个控制者。重复故障采一组带时间的帧，用 tools.replay.frame_sheet 合成，故障前约一秒看密一点，其他时段跳帧。把少量实拍帧放在本地 tests/fixtures 回放，不提交截图或账号资料。按用户要求做单帧 A/B 时，用同一 Worker 和同一帧比较输出，不把「看起来更干净」算作提升。只有可复现的改善才改识别器。

- 忍术共用 BattleNinjutsuReader 与 BattleNinjutsu。区分就绪、按下回执、图标仍亮及实际消耗。双椒要保护两次分招后的原按钮收尾。乱斗的切流派头像和封印图标不能当忍术。余额角标会遮住上方满环，蓝图标本身不代表已满。
- 商店先查金标，再识别可买卡牌。强壮和保命优先。每次点击后读新帧，核对原卡位转灰，再找下一张，直到没有可买卡位。不读余额。避障用掉坑前帧校准取消下翻和起跳时机，拿连续木桥作负例，避免桥墩误判成断崖。
- 小队预览不是已启用。优先核对使用中。若实机显示装备成功但左栏遮住标记，核对本次确认回执与成功结果，必要时滚动左栏复查，再返回原页面。推动任务进度与猜测卡牌、排名、队伍是两回事。
- 邀请和意外跳转先定位遮挡层。区分拒绝、同意和隐藏，隐藏不等于已处理。只按活动归属、来源和等级规则响应，并验证确实回到可继续的安全页面。

按问题补正反回放，使用 tools.testing.worker_replay 对齐 Worker 和测试程序的哈希。报告缺少的历史素材，不把离线通过当作实机通过。部署前用 build_assistant.ps1 -StageOnly 验证候选包。有部署授权再停指定会话，用 -Promote 替换 dist。旧本地活动 DLL 绑定 Worker MVID，换包时应预检并针对新 Worker 重编实际安装的覆盖，保留旧文件。按用户授权重启正确的任务和实例，以新 PID、当前配置和实机进度确认。无限模式至少区分进场、结算和重新匹配，不把进程存在当作跑通。
