---
name: ninja3-script-dev
description: 在 mumu-sflow 为忍3助手新增或扩展 C# 游戏脚本。适用于接入活动、日常领取、组队、战斗动作、策略开关及其离线回放。已有脚本卡住、误判或部署未生效时先用 ninja3-activity-debug 定位。
---

# 忍3助手脚本开发

正式实现位于 `worker/`。先按[项目约定](../../../AGENTS.md)保护现有改动，再用[活动索引](../../../docs/ACTIVITY_DEBUGGING.md)找到相近流程。以下路径从仓库根目录解析。

## 先定义什么算完成

根据需求和已有画面，列出入口、可操作证据、预期变化、停止条件。只对有歧义的分支补时序或反例。缺少实拍时可以先实现状态转移和模拟测试，把待确认的图块、按钮或结果列为未验证项。不要猜坐标、付费条件或领取结果。

以[雪落领取](../../../worker/Activities/WarmSnow/WarmSnowClaimFlow.cs)为例，`Decide` 只提出动作，`ConfirmDispatch` 记录已送出的动作。可把下表直接转换为序列测试。

| 观察 | 可以做什么 | 仍需核实 |
| --- | --- | --- |
| 圣物行可领，击杀行也可领 | 只提交圣物领取，等待该次触控回执 | 未送达时不能进入已领取状态 |
| 按下成功，旧列表仍亮 | 在等待期内先不重复点 | 奖励页或原行状态 |
| 出现属于本次领取的奖励页 | 确认一次，回查列表 | 关掉弹窗不能证明圣物行已领取 |
| 圣物行已领取，击杀行仍可领 | 再处理击杀行 | 两行均确认后才满足该活动日常条件 |

## 选一个最接近的实现

仅打开相关范例。沿用已有活动的页面对象、计时和控制器。一个页面可直接写在活动内，有独立确认或恢复条件的流程可拆成小状态机。

| 要做的事 | 读这些实现 | 可复用的判断 |
| --- | --- | --- |
| 单页领取、无奖励返回 | [MailboxRewards](../../../worker/Activities/Daily/MailboxRewards.cs)、[VerifiedPageWait](../../../worker/Navigation/VerifiedPageWait.cs) | 区分空列表、领取回执和已回主页。按下成功且预计抬手后，同代次两个连续新帧命中目的页才可缩短菜单等待。证据不足沿用原期限。 |
| 动态商品与库存 | [CoinShop](../../../worker/Activities/Daily/CoinShop.cs)、[OcrQueue](../../../worker/Vision/OcrQueue.cs) | OCR 绑定请求帧和区域，结果返回时复核同一卡位仍稳定。购买前识别币种，页面或库存变化后让旧结果失效。 |
| 滚动日常与跨局计数 | [IntelligenceActivity](../../../worker/Activities/Intelligence/IntelligenceActivity.cs)、[RegionalBoss](../../../worker/Activities/Regional/RegionalBoss.cs) | 情报合并滚动前后进度，区分未知、未完成和已领取。地区首领按成功结算时的 `DailyProgress.GameDay` 与对局 ID 去重，覆盖跨日和重复结算。 |
| 自建队、邀请与恢复 | [FamilyBoss](../../../worker/Activities/Family/FamilyBoss.cs)、[BountyRecruitment](../../../worker/Activities/Bounty/BountyRecruitment.cs)、[WarmSnowDaily](../../../worker/Activities/WarmSnow/WarmSnowDaily.cs) | 稳定页才扫描在线行。邀请一批后收起名单复查开战按钮，区分已邀请、已入队和可开战。受邀跳转失败时须由原活动的专属画面确认归属。 |
| 战斗技能、连携、卡牌 | [BattleKernel](../../../worker/Combat/BattleKernel.cs)、[WarmSnowCombat](../../../worker/Activities/WarmSnow/WarmSnowCombat.cs)、[BattleCardBelt](../../../worker/Combat/BattleCardBelt.cs) | 活动提供布局和释放条件。共用控制器处理时序、触点占用与撤回。区分本帧可见、此前见过、已按下和实际消耗。多段技能核对同一槽位的新提示，左右槽分别验证。 |

## 接入现有链路

扩展现有活动只检查受影响的环节。新增任务时从一个相近 ID 顺着调用链查，避免漏接入口或误改其他模式。

1. **核对标识。** `worker/Program.cs` 解析任务参数并调用 `daily.Add` 或 `AddLongRunning`。`worker/Activities/Activities.cs` 注册策略工厂，`tools/build/build_activity.py` 的 `SOURCES` 列出外置 DLL 实际编入的文件。家族首领的任务参数是 `family_boss`，自建、受邀分别加载 `family-boss`、`family-boss-invite`，名单回放用 `family-boss-roster`。不要靠替换连字符推算。
2. **确定契约。** 参照 [ActivityContracts](../../../worker/Activities/ActivityContracts.cs) 选 `IActivity`、`IActivityStatus` 或带结果的接口。让 `Create` 签名、注册委托和调用方一致。通过 `Activities` 的 `Factory` 或 `For(id)` 创建可替换策略。跨 DLL 的接口和结果类型归宿主，释放活动自己持有的读图器和 `Mat`，借用的共享队列由宿主管理。
3. **接入导航。** 沿 `DailySequence` 的任务标签、`TaskMenuDestination` 和 `TaskMenuNavigation` 检查可从哪些页面开始，默认目的地是主页。共用入口放在 `GameScreen.Navigation.cs`，活动专属面板在对应活动中识别。只在当前画面确认出口后返回。持续活动需要让位时参考 `IActivityCheckpoint` 或 `IDeferredActivityHandoff`，支持从邀请中原地恢复时参考 `IInvitationResume`。
4. **按需暴露选项。** 多活动共用规则由控制器实现，调用方传入活动差异。区分配置默认值、活动覆盖和运行时状态。涉及用户设置时核对 WinUI 每实例的读取、保存、取消、旧配置默认值、启动参数及 Worker 解析。诊断入口的 `WORKER_DAILY_CHOICES` 由 `CHORES` 和额外任务组成，按任务类型同步参数校验、转发和状态测试。新增模板同步资源清单、打包和活动索引。

## 帧循环与失败处理

- **识别。** `Recognize` 从本帧提取页面、控件或必要图块。MuMu 原始帧按现有读图器转换，注意上下方向、RGBA 与 OCR 所需 BGRA。缓冲会复用，需要跨帧保存的证据要复制。先确认页面，再查小范围控件。用独立锚点排除同色背景、遮挡层和相似弹窗。
- **决策。** `Decide` 用同一 `FrameStamp` 经 `GameScreen` 和 `TouchLoop` 提交动作。`Tap` 返回是否受理。需要按下回执时用 `TapAt(..., pressed: receipt)`，按下后等新帧验证游戏效果。触点忙时继续观察画面，避免覆盖在途动作。用 `Qpc` 管理间隔和截止时间，帧循环内避免阻塞等待。菜单、监听和战斗按需选 `CaptureContext`。
- **换场。** 确认换场后用 `touch.ChangeScene` 作废当前代次，等新帧再操作。清理阶段性的候选、在途回执和 OCR 请求，保留已核实的业务进度。对会改变控制器状态的观察也防重复帧、倒序帧和旧代次，参考 `BattleFrameOrder`。
- **无进展。** 给当前动作和整段流程分别设上限。加载闪烁或回到原页面不能反复重置进展计时。参考 [WarmSnowSafeRoom](../../../worker/Activities/WarmSnow/WarmSnowSafeRoom.cs)，暂离后复查任务仅完成了复查，进入下一可交互阶段才确认恢复。无法安全退出时停止猜点。
- **交回调度。** [DailySequence](../../../worker/Scheduling/DailySequence.cs) 在 `Completion` 成功后调用 `Entry.Save`。普通活动错误走重试，需在指定时刻复查用 `RecheckAt`。只有确实要让本轮调度在该游戏日内跳过任务时才用 `ActivityDeferredTodayException`。工厂返回 `null` 会被当成此次检查已完成，不能用它表达识别失败。

## 用回放验收

- 先把可公开的判断做成无需私有素材的测试。用 [AdaptiveNavigationTests](../../../tests/Ninja3Worker.Tests/AdaptiveNavigationTests.cs) 的模拟帧时间戳和按下回执覆盖等待、拒绝、重复帧和换代。用 [MockTouch](../../../tests/Ninja3Worker.Tests/Devices/MockTouch.cs) 断言目标、顺序、次数和禁止点击的分支。
- 实拍测试按需补相似页面、遮挡、无目标和动作后的新帧。参考 [WarmSnowSafeRoomTests](../../../tests/Ninja3Worker.Tests/WarmSnowSafeRoomTests.cs) 遮掉关键锚点，再用 [ActivitySettlementReplay](../../../tests/Ninja3Worker.Tests/Replays/ActivitySettlementReplay.cs) 验证连续动作。检查素材确实存在，部分测试缺图时会直接返回。
- 按[开发流程](../../../CONTRIBUTING.md)选择构建和离线命令。新增策略同时验证对应 ID 的编译绑定和行为。报告覆盖了哪些分支、实际执行的版本、缺失的素材和未验证的实机结果。
