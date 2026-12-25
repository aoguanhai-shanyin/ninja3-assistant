# 按活动调试 C# 策略

可以直接告诉 Agent「只调试 `bounty_s` 的 S 级列表刷新，先回放，报告刷新前画面和模拟点击」或「只调试 `boss-profile` 的过期动作，验证这次编译的 DLL，不启动游戏」。给出**活动 ID、现象、预期结果和素材位置**即可指定范围。有实测需求时，再说明 MuMu 实例和允许的动作。

## 选中一个模块

从仓库根目录运行以下 PowerShell。使用 Python 3.12 虚拟环境、.NET 11 SDK 和准备好的 Worker。示例使用正式包及其资源。修改内置实现时，先按[开发流程](../CONTRIBUTING.md)构建新的 Worker，再把 `$worker` 指向该构建。涉及资源改动时，将 `$assets` 改为新候选包的 `worker/assets`。

```powershell
$py = '.\.venv\Scripts\python.exe'
$sdk = if (Test-Path '.\build\dotnet11\dotnet.exe') { (Resolve-Path '.\build\dotnet11\dotnet.exe').Path } else { 'dotnet' }
$worker = (Resolve-Path '.\dist\Ninja3Assistant\worker\Ninja3Worker.exe').Path
$assets = '.\dist\Ninja3Assistant\worker\assets'
$id = 'bounty_s'
$out = ".\build\debug-activities\$id"
& $worker --mode activity-abi
& $py -m tools.build.build_activity $id --worker $worker --dotnet $sdk --output-dir $out
```

`activity-abi` 列出所选 Worker 的活动 ID 和构建标识。构建成功会生成 `$out\$id.dll`，并已用同一个 Worker 校验文件的活动标识、宿主版本及工厂签名。这个步骤可以独立于游戏运行。[构建清单](../tools/build/build_activity.py) · [注册工厂](../worker/Activities/Activities.cs)

## 选一次行为验证

下面的命令使用上文选定的 `$worker`。开发版从同一份源码按[开发流程](../CONTRIBUTING.md)发布 Worker 和测试程序。回放工具优先查找整包构建时按 Worker 哈希保留的测试程序，其次查找 `build/worker-tests/Ninja3Worker.Tests.exe`，也可用 `--runner <路径>` 指定。工具会比对两边 `Ninja3Worker.dll` 的 SHA-256。回放仍内置于历史发布包时，省略 `--runner` 可使用该包自带的回放。

| 要定位的问题 | 离线操作 | 看什么 |
| --- | --- | --- |
| 某项日常识别或决策错误 | `& $py -m tools.testing.verify_daily_worker --worker $worker --assets $assets --tasks bounty_s` | 只回放该任务的固定画面，检查退出码和该项 `passed`。需要本地历史素材，精确路径在 [cases()](../tools/testing/verify_daily_worker.py)。 |
| 不停服维护时反复点入口 | `& $py -m tools.testing.worker_replay --worker $worker --mode verify-activity-settlement --activity maintenance --repository . --assets $assets` | [维护回放](../tests/Ninja3Worker.Tests/Replays/MaintenanceReplay.cs)使用本地 `tests/fixtures/evidence/2026-12-17/maintenance/` 的深渊和祈福画面，核对停止连点、保留进度、下一项继续及 5 分钟后复查。无截图时运行 `MaintenanceTests`。 |
| 忍术出手、武器二段、连携或周末活动识别延迟 | `& $py -m tools.testing.worker_replay --worker $worker --mode verify-combat-performance --repository . --assets $assets --rounds 5` | 使用完整候选包资源。查看各组的平均值、P50、P95 和周末推理后端，详见[回放范围](../tests/README.md#忍术武器连携和周末活动)。 |
| 悬赏列表出现邀请后错误进队 | `& $py -m tools.testing.worker_replay --worker $worker --mode verify-activity-settlement --activity board-invite-152 --repository . --assets $assets` | 使用固定画面检查接受、拒绝及进入房间的动作。其他场景的输入见[场景分发](../tests/Ninja3Worker.Tests/Replays/ActivitySettlementReplay.cs)。 |
| 缺少游戏截图，先查调度或计数 | `& $py -m tools.testing.worker_replay --worker $worker --mode verify-regional-boss-progress` | 使用临时进度目录和子进程，检查重复结算、并发计数和次日重置。 |
| 验证选中的 Boss 策略 DLL | 运行下一段版本校验 | 暂停、过期帧及触控回执断言直接运行候选 DLL 的时间线实现。 |

普通 S 和逆袭 S 用 [TeamBoardJoin](../worker/Navigation/TeamBoardJoin.cs) 处理刷新后的新帧、首按、跟按与停止。无提示或提示“队伍人数已满”时，只要新帧仍能确认原卡位的 S 标和加号，就按设置的间隔继续点。其他提示立即停止连点，加入成功后等待进房。原卡位连续 5 秒无法确认时才允许因丢失目标刷新。

刷新和入队准备时暂用 60 Hz 请求帧，保留用户的常规帧率。两种列表共用 [BountyBadgeMatcher](../worker/Activities/Bounty/BountyBadgeMatcher.cs)。首卡在固定位置严格匹配成功即可读同卡加入键，位置偏移或不确定时用 OpenCV 依次搜索六个卡位。校验弹窗、房间等级和准备状态。测量从画面可见到 SDK 按下时要计入等帧时间，不能只报识别耗时。用 `TeamBoardJoinTests` 和 `BountyOrderSpeedReplayTests` 检查跨代、滑动错位、不同等级、满员动画和其他提示。逆袭列表用普通悬赏实拍帧与逆袭控件合成。

要复现已有共享素材的 S 级悬赏录制，选 `--tasks bounty_s_115602`。素材、入口点击和连点停止条件见[三帧回放说明](../tests/README.md#s-级悬赏的三帧回放)。

常规日常和结算回放调用所选 Worker 程序集内置的策略。只重新编译外置 DLL 时，这些回放仍会执行原有的内置策略。插件装载机制另有 [verify_activity_plugins](../tools/testing/verify_activity_plugins.py)，它用测试邮件 DLL 验证调度、替换和卸载，并构造错误的 Boss 策略验证预检能捕获回归。

下面的 Boss 示例仅使用模拟输入，无需私人截图。它按候选文件的完整 SHA-256 约束预检，文件缺失或加载回退都会因版本不符而失败。

```powershell
$id = 'boss-profile'
$out = ".\build\debug-activities\$id"
& $py -m tools.build.build_activity $id --worker $worker --dotnet $sdk --output-dir $out
if ($LASTEXITCODE) { throw 'Boss 策略编译或绑定失败' }
$events = & $worker --mode activity-abi | ForEach-Object { $_ | ConvertFrom-Json }
$abi = ($events | Where-Object event -eq 'activity-abi').value
$version = '{0}:sha256:{1}' -f $abi, (Get-FileHash "$out\$id.dll" -Algorithm SHA256).Hash
& $worker --mode verify-boss-profile --activity-directory $out --boss-strategy-version $version
```

查看 `verification.value.passed`、`strategyVersion` 和 `mock` 各项断言。若要同时验证用户导出的配置，加 `--boss-profile <本地配置.json>`，配置引用的 ONNX 文件也须就绪。`--activity-directory` 仅用于离线预检。准备实测时对目标 Worker 安装策略，去掉该目录参数，用实际配置重新预检。核对回执中的 SHA-256 与已安装 DLL 一致，把这次返回的 `strategyVersion` 传给启动命令的 `--boss-strategy-version`。[Boss 调试器说明](../tools/replay/hayabusa_editor/使用说明.md)

## 活动索引

第一列是独立构建的 ID，第二列链接到 `worker/` 下的主源码。共用源码的 ID 可以分别构建，完整的附属 C# 文件列表见[构建清单](../tools/build/build_activity.py)。离线列的「日常」指 `verify_daily_worker --tasks <ID>`，「场景」指测试程序的 `--mode verify-activity-settlement --activity <场景名> --repository .`。这两类通常需要 `tests/fixtures/` 下的本地回放。表中 `verify` 和 `verify-*` 回放通过上文的 `worker_replay --mode` 执行。Boss 策略 DLL 的 `verify-boss-profile` 预检直接在目标 Worker 执行。

实测列的「日常」指控制器 `--command start --mode run --daily-tasks <任务名>`。其他以 `--` 开头的活动开关接在 `--mode run` 后。需要单选时只传目标活动，保留目标本身所需的邀请、时段和配置条件。

| 活动 ID | 主源码 | 定向离线入口 | 实测选择 |
| --- | --- | --- | --- |
| `monthly` | [MonthlySignIn.cs](../worker/Activities/Daily/MonthlySignIn.cs) | 日常，另有场景 `monthly-eleven` | 日常 `monthly` |
| `limited` | [LimitedSignIn.cs](../worker/Activities/Daily/LimitedSignIn.cs)、[TenDaySignInPage.cs](../worker/Activities/Daily/TenDaySignInPage.cs) | `verify-limited` 检查领取、奖励、已签到三帧。[LimitedRotationTests](../tests/Ninja3Worker.Tests/LimitedRotationTests.cs) 覆盖登录弹窗、同屏 UP 逐池切换、武器池与关闭选项。登录单次领奖不写入整轮进度 | 日常 `limited` |
| 节日礼包弹窗 | [PresetConfirmation.cs](../worker/Navigation/PresetConfirmation.cs)、[GameScreen.cs](../worker/Navigation/GameScreen.cs) | [FestivalGiftTests](../tests/Ninja3Worker.Tests/FestivalGiftTests.cs) 覆盖免费、售罄、付费替换、触控失效与恢复。异常回放核对 `FestivalGift` 及具体目标 | 登录和日常共用，核对右上角关闭与上方档位。已有售罄章时只关闭 |
| `blessing`、`weapon`、`curse` | [FreeDailyAttempt.cs](../worker/Activities/Daily/FreeDailyAttempt.cs) | 日常，传对应 ID，咒印入口另有场景 `curse-entry` | 日常，传对应 ID |
| `bounty_shop`、`daily_shop` | [CoinShop.cs](../worker/Activities/Daily/CoinShop.cs) | 日常，传对应 ID，场景 `shop-buttons` | 日常，传对应 ID |
| `house` | [HouseTraining.cs](../worker/Activities/Daily/HouseTraining.cs)、[HousePortrait.cs](../worker/Navigation/HousePortrait.cs) | [HouseRecoveryTests](../tests/Ninja3Worker.Tests/HouseRecoveryTests.cs)（本地 `tests/fixtures/runtime/house-food-20261224/`），另有场景 `house-interrupt` | 日常 `house`，购买饭团只取消，重试时核对原头像、5 饭团费用和新倒计时 |
| `friend_rice` | [FriendRice.cs](../worker/Activities/Daily/FriendRice.cs) | 日常 | 日常 `friend_rice` |
| `village` | [VillageSweep.cs](../worker/Activities/Daily/VillageSweep.cs) | 日常，另有场景 `village-reward-tooltip` | 日常 `village` |
| `rank` | [RankRewards.cs](../worker/Activities/Daily/RankRewards.cs) | 日常；`RankRewardsTests` 验证领取区和预览，`NavigationHandoffTests` 验证失败后回主页 | 日常 `rank`。超时不写完成，调度器需在新帧确认主页后再开下项 |
| `pet_feed` | [PetPatrol.cs](../worker/Activities/Daily/PetPatrol.cs) | 日常，主页入口用 `verify-pet --home <空闲主页图> --after <巡逻倒计时主页图>` | 日常 `pet_feed`，可指定 `--pet-feed-reward` |
| `arena_reward` | [ArenaRewards.cs](../worker/Activities/Daily/ArenaRewards.cs) | 日常 | 日常 `arena_reward` |
| `budo` | [BudoActivity.cs](../worker/Activities/Budo/BudoActivity.cs)、[页面](../worker/Activities/Budo/BudoPage.cs)、[赛程](../worker/Scheduling/BudoSchedule.cs) | [BudoTests](../tests/Ninja3Worker.Tests/BudoTests.cs)、[入口及合成页回放](../tests/Ninja3Worker.Tests/ArenaSettlementTests.cs) | 日常 `budo`，默认关闭，[待开赛验证](#武道大会) |
| `arena_gale` | [ArenaGale.cs](../worker/Activities/Daily/ArenaGale.cs) | [ArenaGaleTests](../tests/Ninja3Worker.Tests/ArenaGaleTests.cs)（本地疾风实拍） | 日常 `arena_gale`，每实例每天最多开局一次，消耗 1 个饭团 |
| `landlady_quiz` | [LandladyQuiz.cs](../worker/Activities/Daily/LandladyQuiz.cs) | `quiz-six` 验证答案反馈，`quiz-152-gift` 验证送分题的两个相同错误选项以及普通题重复保护 | 日常 `landlady_quiz` |
| `bounty`、`bounty_s` | [DailyBounty.cs](../worker/Activities/Bounty/DailyBounty.cs) | 日常，分别传 ID。场景 `bounty-quick-join` 核对普通悬赏快捷加入、结算后重试、等级不符和次数用完，可传 `--plugin <bounty.dll>`。另有 `bounty-defeat`、`bounty-s-refresh` | 日常，传对应 ID，普通悬赏按配置传 `--bounty-grade` |
| `bounty_order` | [DailyBounty.cs](../worker/Activities/Bounty/DailyBounty.cs) / [BountyOwnedOrderPage.cs](../worker/Activities/Bounty/BountyOwnedOrderPage.cs) | `verify-owned-bounty --board <公开列表帧> --owned-list <我的召令列表帧>` 检查选卡。`BountyRecruitmentTests` 检查人数和回执，`BountyOwnedInviteReplayTests` 回放邀请至组队频道的实拍 | `--daily-tasks bounty_order`，只清自己持有的 S 级召令。开启主动邀请且未指定小号时，先扫描好友，再扫描族员。返回房间仍缺人时在组队频道招募一次。至少两名队友准备且允许出发后才开战 |
| `bounty-invite` | [DailyBounty.cs](../worker/Activities/Bounty/DailyBounty.cs) | 场景 `board-invite-152`、`hall-invite`、`bounty-guest-room` | 日常 `bounty` 或 `bounty_s`，开启被动邀请后由符合配置的来邀触发 |
| `mail` | [MailboxRewards.cs](../worker/Activities/Daily/MailboxRewards.cs) | 场景 `mailbox-empty`、`mailbox-attachment` | 日常 `mail` |
| `battle_pass` | [BattlePassRewards.cs](../worker/Activities/Daily/BattlePassRewards.cs) | 场景 `battle-pass` | 日常 `battle_pass` |
| `workshop` | [CreativeWorkshop.cs](../worker/Activities/Workshop/CreativeWorkshop.cs) | 场景 `creative-workshop`、`workshop-course` | 日常 `workshop` |
| `regional_boss` | [RegionalBoss.cs](../worker/Activities/Regional/RegionalBoss.cs) | `verify-regional-boss-progress`。有素材时运行 `verify-regional-watch --repository .` 和 `RegionalJoinDeadlineTests`，核对新队优先、无提示和满员时持续连点、其他黑色提示停点、预排一秒及撤销。战斗用 `verify-regional-boss-policy --repository .` | 日常 `regional_boss` |
| `family-boss`、`family-boss-invite` | [FamilyBoss.cs](../worker/Activities/Family/FamilyBoss.cs) | `family-boss-create`、`family-boss-claim` 覆盖建队领奖。场景 `family-boss-roster` 检查裁切名单、跳过战斗中成员、过期输入重试、未就绪时继续邀请第 4 人及能出发时优先开战。加 `--plugin <family-boss.dll>` 可核对实际加载的策略及 SHA-256。`family-boss-152-abyss-recovery`、`family-boss-152-slow-load`、`family-boss-152-hard-locked` 回放误入深渊、慢载入和困难未解锁 | 自建用日常 `family_boss`。来宾用 `--family-boss-help`，等待邀请 |
| `family-war` | [FamilyWarActivity.cs](../worker/Activities/Family/FamilyWarActivity.cs) | `family-war-152-shortcut`、`family-war-152-team-settlement`、`family-war-152-top-scroll` 覆盖进场、团本提交和积分页。`family-war-152-head-decision`、`family-war-152-head-defeat`、`family-war-152-final-score-scroll` 回放头目战决策、战败和赛后积分页。另有 `family-war-return-for-upper-chest`、`family-war-last-five-seconds` | `--family-war-enabled`。补位用 `--family-war-autofill` |
| `family-abyss`、`family-abyss-rewards` | [FamilyAbyssChallenge.cs](../worker/Activities/Abyss/FamilyAbyssChallenge.cs) | [调度回放](../tests/Ninja3Worker.Tests/Replays/FamilyAbyssScheduleReplay.cs)用 `verify-family-abyss-schedule`，无需截图。[战斗回放](../tests/Ninja3Worker.Tests/Replays/FamilyAbyssBattleReplay.cs)用 `verify-family-abyss-battle`。配卡场景 `family-abyss-card-prestart`、`family-abyss-card-attempt-drop` 验证开战前六白及掉次数换保命卡。其他固定场景包括 `family-abyss-preparation`、`family-abyss-rewards`、`family-abyss-settlement` | `--family-abyss-enabled`，调度器按时段分别创建挑战或领奖策略 |
| `abyss` | [AbyssPreparation.cs](../worker/Activities/Abyss/AbyssPreparation.cs) | 场景 `abyss`、`abyss-claims`、`abyss-full` | `--abyss-enabled` |
| `intelligence` | [IntelligenceActivity.cs](../worker/Activities/Intelligence/IntelligenceActivity.cs) | 场景 `intelligence`、`intelligence-match`。单帧用 `intelligence-screen-probe --image <图> --cpu` | `--activity-enabled --activity-mode daily` |
| `xumi` | [XumiTrials.cs](../worker/Activities/Xumi/XumiTrials.cs) | 场景 `xumi`。录制目录可用 `verify-xumi-combat --runs <目录>` | `--xumi-enabled` |
| `weekend-rotation` | [WeekendRotation.cs](../worker/Activities/Weekend/WeekendRotation.cs) | 场景 `weekend-rotation`、`weekend-rotation-invitation` | 如 `--weekend-rotation multiplayer=daily`，按开放状态交给子活动 |
| `oni` | [WeekendOni.cs](../worker/Activities/Weekend/WeekendOni.cs) | 场景 `weekend-oni-entry`、`weekend-oni-combat` | `--weekend-enabled --weekend-activity oni --weekend-mode daily` |
| `brawl` | [WeekendBrawl.cs](../worker/Activities/Weekend/WeekendBrawl.cs) | `weekend-brawl` 覆盖进场、跳过接力和宝箱积分。`weekend-brawl-advance-wait` 和 `weekend-brawl-advance-timeout` 用 185 实机无 HUD 帧验证等待第二轮及超时上限。`weekend-brawl-card-equip` 验证选牌和装备复查 | `--weekend-enabled --weekend-activity brawl --weekend-mode daily --weekend-squad 0` |
| `multiplayer`、`samescreen` | [WeekendRace.cs](../worker/Activities/Weekend/WeekendRace.cs) | 场景 `weekend` 回放多人竞速。`weekend-rotation` 含同屏入口识别 | `--weekend-enabled --weekend-activity <ID>` |

`--weekend-squad` 与 `--bounty-squad` 独立。`0` 沿用已部署小队，`1`–`20` 指定周末小队。

`squad-ten-equip-hidden` 重放 185 切换到小队 10 后，左栏把「使用中」标记滚出可见区的实机画面。回放验证已有确认点击时核对装备成功提示，以及错过提示后滚动左栏重查「使用中」，两条路径都须返回主页才记录小队已确认。

`brawl-other-task-recovery` 从误入的乱斗轨迹、结算、宝箱说明、大厅和介绍页退出，再继续原任务。战斗中不猜退出坐标。`brawl-rotate-recovery` 验证周末轮换启动时先退出遗留结算，再按原目标继续。两种恢复都不会给旧对局补记进度。

`family-ss-plus-invite` 在实机邀请底图上合成族员 SS+ 标题，验证拒绝超出支持等级的邀请后继续任务。`board-invite-152` 同时验证普通合规邀请仍可接受。

乱斗回放用 `tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/` 的本地实机帧，模板按资源清单放入 `assets/weekend-brawl/`。宝箱积分和排名分是两项指标，不用排名分判断结算成功。

`weekend-brawl-shop`、`weekend-brawl-shop-mixed` 和 `weekend-brawl-shop-insufficient` 分别验证优先购买强壮、跳过灰色的优先牌、以及全灰时不点击。金色鱼标确定可购买卡位，卡面图标确定优先级，不读取余额、价格或卡牌文字。`weekend-brawl-shop-live-layout` 覆盖 185 实机的大标题和较宽卡位。不限场次用 `--weekend-mode unlimited`，与所选日常同时启用时先清理日常。

`weekend-brawl-shop-live-hud` 使用遮住余额的购买帧及保留实机余额的灰色帧，验证按卡牌金币图标而不是余额数字决定购买，并在被点击的卡位变为不可买后确认。

`weekend-brawl-shop-repeat` 验证一次商店弹出期间，买下强壮后继续购买剩下的金标牌，全部变灰才停止点击。

忍界乱斗有三个独立目标。`daily` 领满 3 个积分宝箱就停，`silver` 领到银箱就停，`unlimited` 不因宝箱进度停止。`weekend-brawl-goals` 使用实机宝箱说明页及替换计数数字的对照帧，验证两个宝箱条件独立生效，以及两种都领满后仍继续确认匹配。

`weekend-brawl-survival` 对照低血地刺与无障碍实机帧。`weekend-brawl-ninjutsu` 回放 185 的兔形跳跃 HUD，核对忍术按钮出现在头像上方和下方时都能点击，首次点击后仍就绪能独立重试，封印和头像区域不触发忍术输入。悬赏、家族深渊、讨伐鬼族、忍界乱斗和竞速共用忍术识别与释放。各活动保留自己的 HUD 布局、释放时机及独立触控通道。双椒的两次分招和最后一次原图标点击由同一套回归验证。

`weekend-brawl-ninjutsu-wallet` 回放金币角标遮住左上忍术环的实机画面，区分冷却、未满和就绪。

`weekend-brawl-sea-spikes` 回放海图珊瑚刺接近角色的画面，验证近身时触发两段跳。对照帧的空中卡牌不会被识别为珊瑚刺。

`weekend-brawl-deep-reef` 用 152 跌进海图深坑前的实机帧验证下沿珊瑚、两段跳，以及短暂漏帧时保留下翻抑制。平地稳定后恢复正常滑步，空中卡牌不触发检测。

`weekend-brawl-fast-pit` 使用 185 的下坡坠坑前序列，验证看到断崖后先停止下翻，并根据断面逼近速度提前两段跳。

`weekend-brawl-rope` 回放熔岩图的绳上和绳下控制，再切回地面。它核对绳索期间没有下翻，地面才恢复滑步。上方有旧竞速地板模板时，另查两次向上输入。

观察掉血或坠落时，先连续采帧，再把关键帧前后合成一张图。例如 `python -m tools.replay.frame_sheet <截图目录> --focus <首次掉血或坠落截图文件名> --before 6 --after 2 --step 0.8 --output <证据目录>/before-death.png`。工具使用本次截图的文件时间标相对秒数，保留关键点附近的原始帧密度。

多人和同屏竞速共用竞速模型。忍界乱斗只在战斗控件上用 WinML 找候选位置，再用 OpenCV 复核前景和亮度。乱斗大厅、匹配、结算与讨伐鬼族入口和大厅直接使用局部 OpenCV。`weekend-oni-ui` 在三张实拍图上核对入口、大厅的控件坐标与返回后的无匹配结果。乱斗回放使用包内的战斗控件模型。
| `boss-profile` | [BossDodgePolicy.cs](../worker/Activities/BossProfile/BossDodgePolicy.cs) | 上面的 `verify-boss-profile` 候选 DLL 校验 | 控制器 `--mode boss-profile --boss-profile <配置> --observe-only --boss-strategy-version <预检版本>` 可只观察 |
| `hayabusa` | [HayabusaTrial.cs](../worker/Activities/Hayabusa/HayabusaTrial.cs) | `verify-hayabusa --timed-touch` 检查教学按键时序与撤回。视频与实帧选项见 [Worker 说明](../worker/README.md) | 控制器 `--command start --mode hayabusa --start-training` 自动进入「SS+级 隼白之影」训练并打一局。`--mode hayabusa` 单独使用时接管当前战斗，`--mode observe` 只观察 |
| `reverse-bounty` | [ReverseBounty.cs](../worker/Activities/Bounty/ReverseBounty.cs) | 场景 `bounty-quota-evidence` 检查房间奖励上限识别。列表可用 `bounty-board-probe --reverse --image <图>` | `--mode run --reverse-bounty-enabled`。与其他任务并用时，待执行任务在安全页面优先 |
| `training-probe` | [TrainingProbe.cs](../worker/Diagnostics/TrainingProbe.cs) | `verify` 检查共用帧循环和触控撤回。训练所进场路径需实机 | Worker 直接用 `--mode training-probe --folder <MuMu目录> --index <实例> --stop-at-setup`，会操作到训练设置页 |

在仓库根目录运行 `dotnet test tests/Ninja3Worker.Tests -c Release --filter FullyQualifiedName~FamilyAbyss` 可单测深渊调度、房间图标和配卡规则。本地准备 152 和 185 的固定截图后，[周五实机截图回放](../tests/Ninja3Worker.Tests/FamilyAbyssFridayRoomTests.cs)会检查跨 20:00、部署栏收起、退队弹窗、掉次数换卡，以及接力回到战斗后只释放一次保命卡。

### 周末活动与深渊备战交接

在 `DailySequence.Decide` 检查 `YieldsToWeekend`。首次选取、运行中跨入开放时段、复查和恢复都要遵守同一顺序。备战收到 `RequestHandoff(true)` 后在局间退出，确认主页并置位 `Parked` 后才可交接。等待期间保留备战实例，周末活动暂缓或结束后由 `Resume()` 继续。无限乱斗仍需等待其他日常，等待条件应排除已经让位的备战。

用 `WeekendPriorityTests` 核对周六 09:00、周日只启用竞速或乱斗、跨 09:00 的入口复查和定时任务插入。只有勾选讨伐鬼族时才从周日 05:00 开始检查轮换。实机分开核对发出通知、结算回主页、读到本期活动、进入本局四个时间点。

### 共用战斗内核与场景边界

[BattleKernel](../worker/Combat/BattleKernel.cs) 分别处理忍术和武器。先核对本帧是否允许出手，再核对按钮、SDK 按下回执和下一帧技能是否消耗。录屏要保留接力前后、按下前后和退出战斗的画面。

| 场景 | 放技能的条件 | 需单独保留的处理 |
| --- | --- | --- |
| 每日悬赏、S、召令、逆袭、地区首领、家族首领、须弥 | 使用悬赏战斗控制器，到首领阶段才用主技能 | 奖励次数用尽时的忍术等待，须弥阵法和红色忍术。专属图标没命中时继续识别常规按钮和分招 |
| 深渊备战、家族战组队副本 | 确认在战斗内即可用两侧武器，跑道无须首领血条 | 展开卡栏时中间槽让位给卡牌。团本另查下移的中间行。备战免费接力重试前再验费用 |
| 家族战野外、家族深渊 | 野外主副武器需血条。家族深渊在首领血条可见且没有避障或接力保护占用时放技能 | 接力要重置角色和输入。保命卡、百分比卡和角色分招各自确认 |
| 雪落单人、多人 | 保留首领血条限制。多人保留何罗神阶段的忍术时机 | 先看符文、满环和宗派技能，核对武器是否进入冷却 |
| 同屏及多人竞速、忍界乱斗、讨伐鬼族 | 识别到相应战斗控件即可使用外侧武器 | 保留双跳、道具和加速。乱斗排除封印、头像，钱包角标遮挡时另验可见环段 |
| 隼白及训练 | 沿用策略的危险判断、保留和训练设置 | 隼白试炼的武器走动作建议，生存训练可留技。训练所可分别指定忍术和武器的释放时机 |

- [NinjutsuGauge](../worker/Combat/NinjutsuGauge.cs) 检查完整的白环、金环或金白混合环。用末段和内外暗边排除灰弧、半圈和闪屏。接力后检查下方按钮，不能只根据角色模板判断。区分忍术特写、真实分招和没有剩余次数的白边。
- [BattleNinjutsu](../worker/Combat/BattleNinjutsu.cs) 处理主忍术、连段与回执。补按要有连续新帧确认，分招优先。冷却、暂停和切场时不得继续使用旧帧。
- [HayabusaWeapons](../worker/Activities/Hayabusa/HayabusaWeapons.cs) 给另一把武器保留至少一秒的切换间隔。已确认按下、图标仍稳定就绪且没有冷却或充能标记时，再按 1、2、4 秒间隔复核。新出现的二段提示和另一把已就绪武器优先于补按。
- 快速回归选用 `SharedNinjutsuGaugeTests`、`ActivityNinjutsuHudTests`、`CombatWeaponRecoveryTests`、`AbyssPreparationCombatTests`、`FamilyWarTeamCombatTests`、`FamilyAbyssBossTests` 和 `SeasonUpdateTests`。缺少本地实拍时要单列跳过项。
- 备战、悬赏和雪落分别验证：正常入场、出手/冷却、场景切换后撤回、结算或安全退出。家族深渊挑战受开放时段约束；有已完成或不开放的情况，记录实机停在什么画面，并附原实机帧回放，不报打通。

训练所共用战斗验证：先在 185 训练所确认敌人攻击力「练习 20%」、出战角色和三星忍宗。手动进场后用候选 Worker 的 `--mode training-probe --shared-combat --folder <MuMu目录> --index 1 --assets <资源目录>` 接管，期间不得并行启动正式 Worker。探针不负责进场、匹配、接力或领取。默认等 Boss 出现再放忍术，`--cast-when-ready` 验证满即开；武器与忍术的时机独立。`--combat-scene-mod <training-combat.dll>` 加载经 Worker 构建标识校验的单局规则，结束时撤回触控并卸载。

严格实拍回放用 `NINJA3_REQUIRED_COMBAT_REPLAY=1` 跑 `BattleKernelReplayTests`，缺素材即失败；普通无素材的 CI 明确跳过。验收时对齐就绪画面、实际按下、角色动画和按钮开始冷却；二段窗口自然耗尽不算主动释放。训练候选不会覆盖正式活动或配置。

[深渊 Boss 回放](../tests/Ninja3Worker.Tests/FamilyAbyssBossTests.cs)覆盖开局留技能、Boss 出现后放大、武器与连携在卡栏展开和收起时的落点，并用模拟输入验证不同候补顺序和每局 10 勾玉上限。单人训练所可验证拾币、技能和一次免费接力，深渊卡栏与付费选人使用活动截图回放。

被移出队伍后的找队流程也在这组测试中。模拟设备用真实队伍卡合成[横向多页列表](../tests/Ninja3Worker.Tests/Replays/FamilyAbyssTeamListFixtures.cs)，校验刷新、滑动方向和实际点击的队伍。列表扫描应保持零次 OCR 调用。

## 主页换主题后的入口回归

好友、活动（月签到）和通灵兽的入口先确认主页，再在小范围内匹配固定字形，只比较字的前景像素；点击点从字形推回上方图标。发布包里若字形被弹窗、邻居按钮或通灵兽倒计时遮掉，不退回到图标猜测；倒计时仍由原来的巡逻逻辑处理。点击后使用新帧识别好友页、签到面板或巡逻页，不把点击发送当成已进入。

`HomeShortcutTests` 使用本地旧主题和雪景实拍、邻居字形覆盖及调暗帧，检查入口坐标、实际触控与目标页。新增主页入口优先采用相同规则，不为每套背景另存模板，也不为固定入口引入 OCR。动态签到次数、巡逻时长和材料数量不在此规则内。

## 多项日常一起卡在「等待任务入口」

先找第一条失败，再核对托盘里对应实例的最新帧。若小队确认失败后，悬赏、邮件等都未真正开始，优先检查共用导航能否退出遗留的小队页，而不是给每项任务加等待时间。小队主页的旧布局和不显示「默认模式选择」的布局共用同一套边界识别；遗留的装备确认只在识别到当前装备问题和「取消」后收起，不会替任务确认装备。

`SquadEntryRecoveryTests` 覆盖布局边界、无 OCR 打开方案列表、落单小队页返回主页后恢复调度，以及未知弹窗不点击。实拍验证需要本地 `tests/fixtures/evidence/2026-12-08/task-entry/185-2.png` 与用例列出的对照帧，素材不提交。

## 单模块实测与交付

先确认目标实例只有一个输入控制者。控制器启动、状态、暂停、恢复及退出见[实测约定](../AGENTS.md#游戏实测)。例如，已连接目标服务后，只调邮件可用 `python -m tools.diagnostics.assistant_control --command start --mode run --daily-tasks mail`。长期实测周末活动时，在 `--command start --mode run` 后加 `--include-timed-dailies`，会从控制服务绑定实例的本机设置中合并已开启的 `house`、`pet_feed`、`village`，保留通灵兽奖励偏好。用 `status` 核对 `include_timed_dailies` 和 `daily_tasks`。未传该参数时仍只运行显式指定的任务。普通日常会按业务规则实际点击或领取，续练和扫荡会消耗饭团，巡逻会消耗特制兵粮丸。`--mode run` 必须显式启用至少一项任务。抢队间隔可用 `--join-interval-ms` 设置，默认 30 毫秒。

需要测试独立更新时，对目标 Worker 构建单个 ID 并加 `--install`。当前用户使用同一构建的实例共享该版本。用 `--versions` 查看下一次冷启动的选择，用 `--rollback` 恢复已校验的上个版本。让 Worker **新建该活动**，在状态日志中核对载入的文件名及哈希前缀，然后通过新帧、期望动作及完成或重试状态验收。Boss 可用完整 `strategyVersion` 核对预检和运行时的策略身份。自动留证的画面可先做[离线异常回放](../worker/README.md#离线异常回放)。

报告写明活动 ID、Worker 构建标识、插件哈希或内置版本、执行的回放场景和结果。若进行实测，再附实例、观察或输入模式、关键画面和进度。缺少素材时列出缺失路径及尚待验证的行为。

### 家族深渊备战三副本对照

在已授权的单一实例上使用 `--mode run --abyss-enabled --review-prep-three`，将本次启动限制为备战活动。复盘按消灭蝙蝠、切西瓜、收集金币各打一次；即使已领奖，也不重复领奖或把复盘登记为日常完成。对照组追加 `--review-prep-baseline`，只关掉新共用的地面避障，不改当前构建的攻击、金币路线或免费接力规则。两轮使用相同帧率、小队与角色。比较确认的结算贡献，以及首次墙、断面前后的连续实拍，不以“提交两段跳”日志代替越障证据。

`AbyssCourseReplayTests` 验证平地和断面。默认读取随代码提交的首关地形片段。需要与完整原图对照时，将 `NINJA3_ABYSS_COURSE_FRAMES` 指向 12 月 13 日的 `prep-185-passive` 目录，测试会额外检查同一段原图。仅在识别出地面双按钮时执行跑道避障，绳索不走此路径。备战和家族战团本复用角色忍术与武器/连携控制器。卡栏以展开标记和黑底白字次数角标确认；卡栏展开时不识别中间武器位，卡牌与武器共享触点，不能同帧下发两个动作。

### 同屏竞速单局复盘

`--weekend-enabled --weekend-activity samescreen --weekend-mode review` 只跑一局：确认计分次数非零后匹配，完成结算、返回大厅后结束，不自动续排。实测以游戏显示的剩余计分次数为上限，不用 Worker 的结算计数推断积分。旧 Worker 如配套加载支持复盘的活动 DLL，可用 `--weekend-mode 4 --weekend-review`；必须先在日志中确认 DLL 已加载并显示「仅一局」，不能把普通模式 4 当成单局。每场结算记录自己的米数、名次和积分增量，再决定下一场的单项改动。

152 的非计分单局可用 `--weekend-mode unlimited --weekend-wall-review`；只有新帧确认剩余积分场次为 0 才会匹配。加 `--weekend-wall-terrain --weekend-wall-two-tap --weekend-wall-fresh --weekend-sprint-test --weekend-opening-assets <assets>` 验证屋顶规则和超级起步。加速由按钮图触发，不等 GO；约 5 秒内按帧用独立触点连续点击，阶段退出、旧帧和真实复活不复用旧触控计划。两段跳与忍术原来共用触点，越障期间保留第二跳，等落地恢复正常跳滑。高屋顶必须同时看见近处暗墙面和亮瓦沿，普通室内和远处背景不触发。回放以 `WeekendRaceSettlementTests` 和本地 `race-tall-roof` 实拍帧分别核对时序和屋顶识别，落地成功还需实机确认。

### 雪落忍界单人日常
离线场景 `warm-snow-safe-room` 用 `tests/fixtures/warm-snow/` 下的休息雕像、赤面鬼传送门、光效魂罐、章节向导、结算向导和商店画面检查单人探索。可加 `--plugin <warm_snow.dll>` 验证独立策略。

- 楼梯背景的休息雕像使用 `rest-statue-stairs-171651.png` 和 `rest-statue-stairs-171810.png` 两张本地实拍。先确认房间计时和菜单。仅在单人探索缺少其他目标时，才对较低分的头像匹配复核左右两团蓝火和底座。模拟第一次触控过期，验证下一帧可以重新靠近。首领门需同时看到红色头像、两侧光环、金色名称和下方的走近提示，进入后还要确认挑战弹窗。
- 探索模式已读日常、房间菜单可见且安全房或雕像连续 12 秒无进展时，尝试一次「暂时离开」、复查日常并续跑。读回日常和回到原房间均不计为恢复成功。须看到可用传送门、后续选择或确认页、战斗或结算。超时后保留已领取的进度并报告暂缓。

在「限时活动 → 雪落忍界」打开「启用雪落忍界单人日常」，或仅验证目标实例时运行候选 Worker：
`Ninja3Worker.exe --mode run --folder <MuMu目录> --index <实例> --daily-tasks warm_snow`。默认关闭，不依赖「每日清理」总开关，不接多人、榜单、商店或成就；单人使用活动试用角色，不切换悬赏小队。

从主页读回两项日常，优先选可识别的圣物房和怪物房，战斗使用共用忍术控制器。出了战斗才回查进度；通过「暂时离开」保存当前局，领取后可继续同一局。两行都显示「已领取」才算完成。入口、装备与场景等待都有上限；失败保留进度，不以点击成功、加载画面或 Boss 掉落代替每日回执。

只读探针：`Ninja3Worker.exe --mode warm-snow-screen-probe --image <1280×720 实机帧> --assets <资源目录>`，不发送触控。实拍回放覆盖装备、宗派入口、绳上与绳下按键、银枭放大忍术、圣物与击杀 0/3 到已领取，不会把多人奖励或成就认成日常。

#### 雪落玩法与回归边界

- 依据：[官方 12 月 10 日公告第四节](https://www.pandadastudio.com/news/20261209165236A7F7817454947BFC97)。单人使用试用血影或银枭，逐级解锁五个难度；秘籍、圣物、货币、商店、回血和 Boss 是不同房型，奖励房也可能有守卫。多人是独立目标，不能把何罗神累计伤害计入单人日常。
- 单人日常读取游戏任务行的击杀 3 个怪物、获得 3 个圣物。只以任务行进度和领取按钮为准，不从房间名称、按下传送门或出现战利品累计。优先对照每场前后的任务计数；暂离可保留存档，不要用「放弃本局」绕过未知房间。
- 185 实拍：安全房可能出现木箱，也可能是蓝魂罐。确认安全房双锚点后才匹配容器图；蓝魂罐点击后蓝魂从 0 到 41、传送门出现，同一帧序列回放应由 Chest 转为 Portal。无安全房锚点则不允许碰容器。资源更新走完整发布，核对 dist 中实际 PNG，不用 UI-only 复用旧 Worker 资源。
- 成就进度与日常两行隔离。可并行观察细雪第一幕、秘籍 20 本、红魂 3 个、橙色圣物 30 件；不要把这些数值的变化当成每日击杀。先以细雪第一幕和自然获得秘籍、红魂为研究路线，不把高难、花费或多人接力加入日常默认行为。新路线出现其他房型时，用“入房→实际交互→下一帧/任务计数”留一组实拍，再补正反回放。

**152 实机路线（12 月 12 日，日常领取后，同一单人存档）**：门上的圣物／秘籍图标表示掉落类型；额外的敌人头像与名字应单独识别。例如同屏出现无敌标的「秘籍」和带「雷神龙」的「圣物」。实测连走两扇无敌标圣物门和一扇无敌标秘籍门，三房均直接开箱，战斗计时保持 01:34；秘籍成就从 11/20 到 13/20（含起始房地上的一本），普通圣物成就增至 16/20。替换核心会把旧圣物留在地上，下一个传送门会弹「未拾取的奖励」，不是没拾到新圣物；须核对已装备的新物和本次确实选择了传送门，不勾「今日不再提示」。

用于下一次日常复测：只缺圣物时优先验证无敌标圣物门；只缺击杀时不再绕去无敌标箱房；两项都缺时，先对照带敌标的圣物门能否同一次交战同时推进两行。不能把成就变化当日常计数，或把没出现敌标当绝对无战斗。先在刷新后用任务面板逐项记前后计数以及到齐耗时。秘籍选择也别按颜色硬排：实机的金色「走火入魔」会令受到的伤害大幅提高，不适合作低配日常默认选项。本次没有验证第一幕通关，也没有改运行中的识别逻辑。

**多人每日伤害（与单人两项并列，不等于冲榜）**：152 实拍入口是「雪落忍界 → 多人模式 → 日常挑战」，读取「今日对何罗神造成伤害」。12 月 12 日 18:58 实机为 0，奖励档显示 100／150／200／300／400 万，分别 100／100／100／200／250 纯净雪花；12 月 10 日公告列的档位不同，运行应从当期游戏页面确认最高档及每档领奖状态，不从首发公告硬编码。公告指日常累计第三关对何罗神的个人伤害，后续需用真实结算和进度回读核实。0 伤害时点击奖品只展示道具说明，不是领奖；当时尚未接入 Worker。完成标准应把单人圣物、单人击杀、多人日常伤害奖励分开，再汇总，不进冲榜挑战。实机截图证据留在本地 2026-12-12/daily-exploration 的 snow-multi 系列。

**152 多人首轮实机回放（12 月 12 日，19:31–19:37）**：公开房列表可能显示未满但实际已满，刷新冷却约 5 秒；新鲜列表中的加号进入房间后，须以绿色「准备」和变为「取消准备」互相验证。自己建房少于 3 人无法开战。五人局从进房到结算约 5 分 46 秒（单样本）。152 首关阵亡，接力需勾玉，未使用；战中榜有 2435，但何罗神结算显示个人 0，返回多人日常页复查仍为 0。这个实拍对照验证不能拿全局伤害、队伍伤害或观战榜作为日常进度。战斗加成界面显示 152 解锁 0/6，生命强化须累计获得 3 执念之魂；不能用蓝魂余额代替该累计值。

只读回放：`python -m tools.diagnostics.warm_snow_multi_probe --daily-reference <日常列表实拍基准> <待测帧...>`。双模板确认列表后只对伤害小区做 OCR；数字不明确返回未知，不把未知视为 0 或完成。该探针不操作房间、战斗或奖励，与正式活动独立。

### 雪落多人日常

在「限时活动 → 雪落忍界」开启「多人日常（400 万）」，可为当前实例设置独立的「雪落多人小队」，下次启动生效。未单设时沿用原来的悬赏小队设置；`--warm-snow-multi-squad 0` 不切小队，1–20 对应已保存方案的编号，不改悬赏或单人。它和单人、持续探索相互独立；仅验证该任务可用 `--mode run --folder <MuMu目录> --index <实例> --daily-tasks warm_snow_multi`。

只从多人日常的公开队伍列表入队，不进冲榜、不开付费复活。房间、准备、战斗和结算按实际画面区分；战斗复用雪落通用忍术、武器和绳索躲避。结算只触发回查，不直接累计单局、观战、队伍数据。只有两次读到稳定的今日个人伤害才推进；达 400 万后不再开局，五档均有领奖回执或已领取标记才算完成。没有可加入队伍或多场伤害未增长时让出调度，保留进度。

多人固定待在绳上，不因绳上危险主动下翻；只在多人战斗画面识别到绳下上翻键时纠正。单人保留双向躲避。前两只首领放武器、连携和左侧飞剑；必须同时确认多人可操作战斗控件、何罗神头像和首领血条才开放忍术与右侧剑反，不用时间、秘籍次数或累计伤害猜阶段。确认何罗神后保持本轮阶段，特效遮挡头像或血条不会再次锁住已开始的忍术。武器与忍术独立处理；武器和宗派技能共用的触点每帧最多一个动作，只在中心冷却数字出现时报告武器消耗，持续未消耗的原图标最多重试一次。

多人列表以实拍模板区分刷新冷却、满房和加入失败。刷新冷却只约束下一次刷新，不挡可见的入队按钮；优先 3/5 房，已确认进房后下一帧即可准备。前两只首领后的增益只在本轮识别到多人战斗后选择。实拍为「选择一项增益」，每张卡有独立的「选择」按钮，不走单人秘籍和确认领悟流程。优先已确认的回能牌，其次飞镖球增益；不主动选消耗生命的飞剑牌，未知牌不按固定位置猜。

`WarmSnowMultiplayerTests` 用本地 `tests/fixtures/evidence/2026-12-14/snow-multi/` 的实拍验证公开列表、备战、战斗、观战、结算与道具提示的区分。领奖边界另有合成测试；历史素材没有 400 万整轮的实机领奖链路，不用测试结果代替实机完成。

### 雪落单人新局难度

- 新局在佛堂默认选细雪（1/5），日常和持续探索共用；已有对局不进难度流程，也不会自动放弃。新局未核实细雪不进传送门。
- 用独立图块识别难度入口、翻页与按钮；看到「选择并返回」只说明是预览，重新打开看到「细雪」和「保留当前难度」才确认生效。不使用 OCR。
- `WarmSnowDifficultyTests` 读取本地 `tests/fixtures/evidence/2026-12-14/snow-difficulty/`：152 已在细雪、185 大雪经中雪切到细雪再回读，以及已开局负例。实拍图和派生模板按资源约定仅保存在本地。

### 2026-12-13｜雪落贯日（185）
- 无量尊者第二流派为「贯日」：飞剑每 4 秒回复 1 次、上限 5；「无相」使飞剑 5 秒不耗次数、冷却 28 秒。万剑是另一套热值机制，不能共用次数判断。
- 先左后右。实机在独立触点 4 上看到 5/5 → 4/5，再看到右键 28 和左键 ∞；窗口内另送出 12 次左触点。触控成功与画面 ∞ 不证明每发命中，更不证明忍术已满。
- 脚本仅在 Boss 血条和对应技能图标成立时使用贯日，确认 ∞ 后连续触发；忍术复用角色分支，并在就绪或接段时优先。绳上/下躲避触点 5 与地面跳跃触点 2 不被飞剑替换。
- 结算每累计 100 点历练获 1 执念之魂（红），可用于天赋且累计获得量解锁多人战斗加成；幽冥之魂（蓝）是单局商店货币，结算清空。

### 2026-12-13｜雪落贯日：圣物和无字出口（185）
- 探索先填空槽，功效／敏捷／力量优先于核心；四格都有才按白、蓝、紫、金严格升级。品质读圣物名称或已装槽位的字色，不根据圣物本身美术猜。核心可能改变满怒机制，留到最后填。
- 预览低于或等于已有品质则直接关比较面板，不装备。新宝箱或下一战才重新搜掉落；同一次掉落至多三次打开尝试，替换留下的旧物不会循环拾取。同一层实际有多个不同来源掉落时，仍应逐个观察是否符合该原则。
- 带房间计时和菜单的安全画面，若没有匹配到有字传送门，可用暗内圈、亮青外圈识别已打开的无字门；仍在显现的半透明门及树影不应乱点。同一个门最多尝试两次。

## 武道大会

按[第 27 届更新公告](https://www.pandadastudio.com/news/20261223160620EC250333D041D69D7F)和[北京时间赛程](../worker/Scheduling/BudoSchedule.cs)调度。积分赛开放时间为 20:00–21:30，淘汰赛为 20:00–22:20。结束时停止新匹配。下一届需先更新赛程。

| 分组 | 积分赛 | 淘汰赛 | 可出战和接力的角色 |
| --- | --- | --- | --- |
| 天枢 | 2026-12-28 | 2026-12-29 | 小黑、小椒、卫鲤、荧 |
| 天璇 | 2026-12-30 | 2026-12-31 | 阿力、伊鹤、紫原、小夜 |
| 天玑 | 2027-01-04 | 2027-01-05 | 琳、洛青、兮兰、戌时、血影 |
| 天权 | 2027-01-06 | 2027-01-07 | 苍牙、银枭、老板娘、隼白 |

勾选「每日清理」中的「武道大会参与奖励」，或使用 `--daily-tasks budo`。沿用已配小队，首发请预先设为本组角色。只有参与任务明确缺进度时才补场。战斗使用共享内核，单局最多提交一次本组免费接力。结算后重读进度，当前 Worker 在同一场次内不会按相同计数再次匹配。只有看到全部领取提示才报告领完。淘汰赛只检查领取，不自动报名或参赛。

12 月 24 日仅确认了决斗场右侧入口。开赛后先在 152 采集分组、奖励页、任务行和展开后的按钮，再核对匹配确认、实际 HUD、免费接力、结算及领取回执。核实任务是否分页或需滚动，逐项与游戏内进度对照。当前回放使用本地入口、合成菜单和训练所战斗帧，不能据此确认当届的任务文案、按钮颜色和档位。

## 竞技场结算和维护页

[ArenaSettlementTests](../tests/Ninja3Worker.Tests/ArenaSettlementTests.cs) 使用本地 `tests/fixtures/runtime/budo-20261224/` 的故障记录和截图，覆盖奖杯结算、晋级、竞技币、竞技场大厅、决斗场和主页。故障记录的三帧原基准均为 `Unknown`，复验时分别断言三帧的场景和落点。另验证疾风备战漏读单个饭团数字 4，以及两个实例的雪落忍界卡片维护提示。维护时单人与多人保留进度，由调度器 5 分钟后复查。
