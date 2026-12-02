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

`activity-abi` 列出所选 Worker 的活动 ID 和构建标识。构建成功会生成 `$out\$id.dll`，并已用同一个 Worker 校验文件的活动标识、宿主版本及工厂签名。这个步骤可以独立于游戏运行。[构建清单](../tools/build/build_activity.py) · [注册工厂](../worker/Activities.cs)

## 选一次行为验证

| 要定位的问题 | 离线操作 | 看什么 |
| --- | --- | --- |
| 某项日常识别或决策错误 | `& $py -m tools.testing.verify_daily_worker --worker $worker --assets $assets --tasks bounty_s` | 只回放该任务的固定画面，检查退出码和该项 `passed`。需要本地历史素材，精确路径在 [cases()](../tools/testing/verify_daily_worker.py)。 |
| 悬赏列表出现邀请后错误进队 | `& $worker --mode verify-activity-settlement --activity board-invite-152 --repository . --assets $assets` | 使用固定画面检查接受、拒绝及进入房间的动作。其他场景的输入见[场景分发](../worker/ActivitySettlementReplay.cs)。 |
| 缺少游戏截图，先查调度或计数 | `& $worker --mode verify-regional-boss-progress` | 使用临时进度目录和子进程，检查重复结算、并发计数和次日重置。 |
| 验证选中的 Boss 策略 DLL | 运行下一段版本校验 | 暂停、过期帧及触控回执断言直接运行候选 DLL 的时间线实现。 |

要复现已有共享素材的 S 级悬赏录制，选 `--tasks bounty_s_115602`。素材下载、固定目录、Worker 版本和四次预期点击见[三帧回放说明](../tests/README.md#s-级悬赏的三帧回放)。

常规日常和结算回放使用**所选 Worker 内置的实现**。只重新编译外置 DLL，旧 Worker 的这些回放仍会执行旧代码。插件装载机制另有 [verify_activity_plugins](../tools/testing/verify_activity_plugins.py)，它用测试邮件 DLL 验证调度、替换和卸载，并构造错误的 Boss 策略验证预检能捕获回归。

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

第一列是独立构建的 ID，第二列是 `worker/` 下的主源码名。共用源码的 ID 可以分别构建，完整的附属 C# 文件列表见[构建清单](../tools/build/build_activity.py)。离线列的「日常」指 `verify_daily_worker --tasks <ID>`，「场景」指 `verify-activity-settlement --activity <场景名> --repository .`。这两类通常需要 `tests/fixtures/` 下的本地回放。其余以 `verify-` 开头的名称为 Worker 的 `--mode`。

实测列的「日常」指控制器 `--command start --mode run --daily-tasks <任务名>`。其他以 `--` 开头的活动开关接在 `--mode run` 后。需要单选时只传目标活动，保留目标本身所需的邀请、时段和配置条件。

| 活动 ID | 主源码 | 定向离线入口 | 实测选择 |
| --- | --- | --- | --- |
| `monthly` | MonthlySignIn.cs | 日常，另有场景 `monthly-eleven` | 日常 `monthly` |
| `limited` | LimitedSignIn.cs | 日常，另有场景 `limited-day-eight` | 日常 `limited` |
| `blessing`、`weapon`、`curse` | FreeDailyAttempt.cs | 日常，传对应 ID，咒印入口另有场景 `curse-entry` | 日常，传对应 ID |
| `bounty_shop`、`daily_shop` | CoinShop.cs | 日常，传对应 ID，场景 `shop-buttons` | 日常，传对应 ID |
| `house` | HouseTraining.cs | 日常，另有场景 `house-interrupt` | 日常 `house` |
| `friend_rice` | FriendRice.cs | 日常 | 日常 `friend_rice` |
| `village` | VillageSweep.cs | 日常，另有场景 `village-reward-tooltip` | 日常 `village` |
| `rank` | RankRewards.cs | 日常 | 日常 `rank` |
| `pet_feed` | PetPatrol.cs | 日常 | 日常 `pet_feed`，可指定 `--pet-feed-reward` |
| `arena_reward` | ArenaRewards.cs | 日常 | 日常 `arena_reward` |
| `landlady_quiz` | LandladyQuiz.cs | 日常，另有场景 `quiz-six` | 日常 `landlady_quiz` |
| `bounty`、`bounty_s` | DailyBounty.cs | 日常，分别传 ID，场景 `bounty-defeat`、`bounty-s-refresh` | 日常，传对应 ID，普通悬赏按配置传 `--bounty-grade` |
| `bounty-invite` | DailyBounty.cs | 场景 `board-invite-152`、`hall-invite`、`bounty-guest-room` | 日常 `bounty` 或 `bounty_s`，开启被动邀请后由符合配置的来邀触发 |
| `mail` | MailboxRewards.cs | 场景 `mailbox-empty`、`mailbox-attachment` | 日常 `mail` |
| `battle_pass` | BattlePassRewards.cs | 场景 `battle-pass` | 日常 `battle_pass` |
| `workshop` | CreativeWorkshop.cs | 场景 `creative-workshop`、`workshop-course` | 日常 `workshop` |
| `regional_boss` | RegionalBoss.cs | `verify-regional-boss-progress`。有素材时运行 `verify-regional-boss-policy --repository .` | 日常 `regional_boss` |
| `family-boss`、`family-boss-invite` | FamilyBoss.cs | 场景 `family-boss-create` 含建队及来宾等待，`family-boss-claim` 查领奖 | 自建用日常 `family_boss`。来宾用 `--family-boss-help`，等待邀请 |
| `family-war` | FamilyWarActivity.cs | 场景 `family-war`、`family-war-last-five-seconds` | `--family-war-enabled`。补位用 `--family-war-autofill` |
| `family-abyss`、`family-abyss-rewards` | FamilyAbyssChallenge.cs | `verify-family-abyss-schedule` 无需截图。场景 `family-abyss-preparation`、`family-abyss-rewards` | `--family-abyss-enabled`，调度器按时段分别创建挑战或领奖策略 |
| `abyss` | AbyssPreparation.cs | 场景 `abyss`、`abyss-claims`、`abyss-full` | `--abyss-enabled` |
| `intelligence` | IntelligenceActivity.cs | 场景 `intelligence`、`intelligence-match`。单帧用 `intelligence-screen-probe --image <图> --cpu` | `--activity-enabled --activity-mode daily` |
| `xumi` | XumiTrials.cs | 场景 `xumi`。录制目录可用 `verify-xumi-combat --runs <目录>` | `--xumi-enabled` |
| `weekend-rotation` | WeekendRotation.cs | 场景 `weekend-rotation`、`weekend-rotation-invitation` | 如 `--weekend-rotation multiplayer=daily`，按开放状态交给子活动 |
| `oni` | WeekendOni.cs | 场景 `weekend-oni-entry`、`weekend-oni-combat` | `--weekend-enabled --weekend-activity oni --weekend-mode daily` |
| `multiplayer`、`samescreen` | WeekendRace.cs | 场景 `weekend` 回放多人竞速。`weekend-rotation` 含同屏入口识别 | `--weekend-enabled --weekend-activity <ID>` |
| `boss-profile` | BossDodgePolicy.cs | 上面的 `verify-boss-profile` 候选 DLL 校验 | 控制器 `--mode boss-profile --boss-profile <配置> --observe-only --boss-strategy-version <预检版本>` 可只观察 |
| `hayabusa` | HayabusaTrial.cs | `verify-hayabusa --timed-touch` 检查定时触控。视频与实帧选项见 [Worker 说明](../worker/README.md) | 控制器 `--mode observe` 可只观察隼白。`--mode hayabusa` 会控制游戏 |
| `reverse-bounty` | ReverseBounty.cs | 场景 `bounty-quota-evidence` 检查房间奖励上限识别。列表可用 `bounty-board-probe --reverse --image <图> --cpu` | 控制器单独 `--mode run` 进入逆袭悬赏，不传日常及其他活动开关 |
| `training-probe` | TrainingProbe.cs | `verify` 检查共用帧循环和触控撤回。训练所进场路径需实机 | Worker 直接用 `--mode training-probe --folder <MuMu目录> --index <实例> --stop-at-setup`，会操作到训练设置页 |

## 单模块实测与交付

先确认目标实例只有一个输入控制者。控制器启动、状态、暂停、恢复及退出见[实测约定](../AGENTS.md#游戏实测)。例如，已连接目标服务后，只调邮件可用 `python -m tools.diagnostics.assistant_control --command start --mode run --daily-tasks mail`。普通日常会按业务规则实际点击或领取。`--mode run` 省略所有任务和活动开关会运行逆袭悬赏。

需要测试独立更新时，对目标 Worker 构建单个 ID 并加 `--install`。此操作会替换当前用户所有实例可见的同名覆盖。已有覆盖先保留可恢复的原文件。让 Worker **新建该活动**，在状态日志中核对载入的文件名及哈希前缀，然后通过新帧、期望动作及完成或重试状态验收。Boss 可用完整 `strategyVersion` 核对预检和运行时的策略身份。

报告写明活动 ID、Worker 构建标识、插件哈希或内置版本、执行的回放场景和结果。若进行实测，再附实例、观察或输入模式、关键画面和进度。缺少素材时列出缺失路径及尚待验证的行为。
