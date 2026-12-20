# 验证范围

## C# Worker 测试

[Ninja3Worker.Tests](Ninja3Worker.Tests/Ninja3Worker.Tests.csproj) 引用正式 Worker 工程。xUnit 用例在工程根目录，[Replays/](Ninja3Worker.Tests/Replays/) 存放活动与时序回放，[Devices/](Ninja3Worker.Tests/Devices/) 存放模拟设备和 SDK 会话验证。[模拟设备](Ninja3Worker.Tests/Devices/ReplayDevice.cs)提供合成帧或固定截图，校验点击位置和滑动终点，在预期触点释放后切换下一帧。SDK 会话的集成检查使用临时编译的模拟 SDK。

```powershell
dotnet test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release
dotnet publish tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release -o build/worker-tests
build/worker-tests/Ninja3Worker.Tests.exe --mode verify-family-abyss-schedule
```

最后一条命令只检查家族深渊调度，无需游戏截图。测试程序的 `--help` 列出全部回放模式。指定正式或候选 Worker 做回放时，使用 `python -m tools.testing.worker_replay --worker <Worker.exe> --mode <回放模式>`。整包构建会把对应的测试程序保存到 `build/ninja3-net11/replay/<Worker SHA-256>/`。工具优先查找该目录，其次使用 `build/worker-tests/Ninja3Worker.Tests.exe`，也接受 `--runner <路径>`，并校验两边 `Ninja3Worker.dll` 的 SHA-256。各活动的模式、素材和参数见[活动调试索引](../docs/ACTIVITY_DEBUGGING.md)。

## 竞速与战斗按钮回归

以下样本随 Git 检出。在 1280×720 画面中按原坐标取样，不缩放或重新压缩颜色。[TestFrames](Ninja3Worker.Tests/TestFrames.cs) 将并排存放的区域还原到各自位置。多块区域高度不同时，从顶部对齐，底部补黑。缺少文件、PNG 解码失败或尺寸不符都会使测试失败。

| 固定输入 | 检查内容 |
| --- | --- |
| [竞速武器](Ninja3Worker.Tests/Fixtures/WeekendWeapons/)和[备战武器](Ninja3Worker.Tests/Fixtures/AbyssWeapons/) | 左右两槽的亮边、二段计时条、角标和切换后的重试。备战样本还保留首领血条的完整判定区域。 |
| [竞速忍术](Ninja3Worker.Tests/Fixtures/RaceGauge/) | 上方半环和下方满环。始终用合成图标核对充能，在本机有正式图标时再用同一组画面复查。 |
| [竞速起点](Ninja3Worker.Tests/Fixtures/WeekendStart/)和[家族战加载](Ninja3Worker.Tests/Fixtures/FamilyWarLoading/) | 开始按钮、匹配等待、加载动画和识别负例。 |
| [地形](Ninja3Worker.Tests/Fixtures/RaceTerrain/)和[玩家血条](Ninja3Worker.Tests/Fixtures/RaceBars/) | 保留弹簧、刀刺、栈桥、滑板和血条识别的采样点及邻域。改变扫描范围或步长时，需从实拍原件重新取样，以免把未采集区域的黑色当成游戏画面。 |

在仅包含 Git 文件的检出目录可运行以下用例。需要 OCR、模型或完整组队过程的用例仍使用本机资源。

```powershell
$filter = @(
    'ActivityNinjutsuHudTests', 'CombatWeaponRecoveryTests', 'WeekendWeaponTests',
    'StartMarkerNeedsTheVisibleButton', 'OnlyTheRealShurikenLoaderExtendsTeamAdmission',
    'RaceBladeTests', 'RaceBoardTests', 'RacePierTests', 'RaceSpringApproachTests',
    'WeekendPlayerRegionTests', 'OnlyTheMarkedSectionsOnTheirOwnMapsUseTheSprings',
    'BambooWalkContinuesWhileTheWallStillBlocksTheSpring'
) | ForEach-Object { "FullyQualifiedName~$_" }
dotnet test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release --filter ($filter -join '|')
```

## 雪落战斗与探索回归

[雪落测试输入](Ninja3Worker.Tests/Fixtures/WarmSnow/)随代码检出。保留判定所需的区域，[WarmSnowFrames](Ninja3Worker.Tests/WarmSnowFrames.cs) 会把战斗按钮还原到原坐标。测试从固定画面建立临时识别参照。输入缺失、无法解码或尺寸不符时会报错。

下面的 40 项测试覆盖血影忍术换位和分招、忍术充能、贯日飞剑和技能优先级、寺庙选派、圣物、天赋与宝箱。只需要检出的文件、.NET SDK 和 NuGet 依赖。仍需本机素材的其他回放按原约定从 `tests/fixtures/` 读取。

```powershell
$filter = @(
    'FullyQualifiedName~BloodShadowRelocationNinjutsuTests'
    'FullyQualifiedName~WarmSnowSharedNinjutsuTests'
    'FullyQualifiedName~WarmSnowGuanriFrameTests'
    'FullyQualifiedName~WarmSnowTalentFlowTests'
    'FullyQualifiedName~WarmSnowRelicTests'
    'FullyQualifiedName~WarmSnowExploreTests.ExploreSelectsComboOnlyOnTheUnchosenPerkPage'
    'FullyQualifiedName~WarmSnowExploreTests.VivoLitVesselIsChestNotAStuckRoom'
    'FullyQualifiedName~WarmSnowSchoolSkillTests.HoldingNinjutsuAllowsFlightButNotCounter'
    'FullyQualifiedName~WarmSnowSchoolSkillTests.FlightWinsWeaponRevisionWhileRopeDodgeStillDispatches'
) -join '|'
dotnet test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release --filter $filter
```

## 家族备战和卡栏

[首关地形](Ninja3Worker.Tests/Fixtures/AbyssCourse/)保留第 138 至 163 帧的灰度区域和原始时间戳。测试先检查连续性和尺寸，再要求第 154 至 159 帧之间发生跳跃，且不能提前触发。设置 `NINJA3_ABYSS_COURSE_FRAMES` 后会额外回放对应的完整原图。目录选择见[活动调试索引](../docs/ACTIVITY_DEBUGGING.md)。

[卡栏和接力区域](Ninja3Worker.Tests/Fixtures/AbyssCards/)用于检查展开状态、剩余次数、价格和重复点击。`BattleCardBeltTests` 使用实拍的接力标题、价格和次数，配合合成卡牌与操作按钮，验证价格不明或未经授权时不购买，确认接力回到战斗后只释放一次保命卡。所有输入都发给模拟设备。

设置 `NINJA3_REPO` 后，同一用例还会从指定仓库加载三张实拍原图及正式包资源。此时缺少私有素材会报错。在已备好这些素材的项目根目录，用下面的命令运行完整战斗回归。

```powershell
$env:NINJA3_REPO = (Get-Location).Path
$env:NINJA3_REQUIRED_COMBAT_REPLAY = '1'
dotnet test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release --filter "FullyQualifiedName~BattleCardBeltTests|FullyQualifiedName~AbyssCourseReplayTests|FullyQualifiedName~BattleKernelReplayTests"
```

## 离线识别性能对照

在同一机器上分别构建基线和候选版本，使用同一份 [VisionPerformanceReplay](Ninja3Worker.Tests/Replays/VisionPerformanceReplay.cs)、本地模板和固定截图。若基线还没有这一入口，在独立源码副本中只补入该回放文件和测试程序的模式登记。按[开发流程](../CONTRIBUTING.md)发布 Worker 与测试程序后，在项目根目录运行以下命令。

```powershell
python -m tools.testing.worker_replay --worker build/core-worker/Ninja3Worker.exe --runner build/worker-tests/Ninja3Worker.Tests.exe --mode verify-vision-performance --repository . --assets assets --rounds 5
```

默认依次测量以下三组，也可用 `--suite` 单独选择。计时排除读盘、初始化和首轮预热。每组检查输出，缺图或结果不符会失败。回执包含样本数、平均耗时和 P50、P95，单位均为毫秒。对比时保持进程配置和轮数一致，交替运行两版，按同一指标计算加速比。

| 参数 | 每轮输入与计时范围 |
| --- | --- |
| `--suite navigation` | 日常读取 6 张截图，跨活动导航读取其中 5 张，每张连续输入两次。包含翻转、灰度转换和页面识别。分别列出切换截图、原图再次确认和两者合计的耗时。 |
| `--suite regional` | 3 张不同战斗帧轮换 8 遍，用已准备的灰度图检查战败和胜利横幅。覆盖战斗中尚未结算的常见路径。 |
| `--suite cards` | 依次读取 16 张不同的家族深渊配卡面板，检查卡槽、库存及自动装备按钮。 |

`--rounds 5` 每次计时 310 次。对比整批耗时，用日常合计、菜单合计、地区结算和配卡各自的 `count × meanMs` 求和，避免重复统计切页和重复帧。两版可按基线、新版、新版、基线，再反过来的顺序各跑四次。若在基准进程中设置 `DOTNET_TieredCompilation=0`，两版都使用这一设置。

这些指标只衡量离线识别。样本比例由这批回放决定。实机采集频率、触控延迟、切换页面所需时间和整套日常耗时需单独验证。

### 忍术、武器、连携和周末活动

[CombatPerformanceReplay](Ninja3Worker.Tests/Replays/CombatPerformanceReplay.cs) 使用相同的计时单位和预热规则。将 `$worker` 指向已构建的候选包内的 Worker。使用包内资源，确保两个版本都带有 `ninjutsu-purple-chain.png`，对比时给旧版指定同一份候选资源。旧版只会加载完整竞速模型。

```powershell
python -m tools.testing.worker_replay --worker $worker --mode verify-combat-performance --repository . --rounds 5
```

- `--suite combat` 在 10 张技能画面上检查手指 3 的模拟按下坐标，`dispatch` 从画面打时间戳计至模拟设备收到按下。每轮另有 8 张画面轮换 20 次，分别测 8 槽、连携单槽和 8 帧武器二段序列。每条序列都检查首击和两次二段提议的时点。测量不包含模拟器采集、真实触控或游戏动画。
- `--suite weekend` 交替输入 4 张竞速画面，每张再输入一次并使用新时间戳。分开统计变化帧和重复帧的识别，计时外核对从比赛切到结算、大厅、资料页的首帧。乱斗使用进入队列后的 12 张战斗帧，计入画面翻转和界面识别。回执会标明推理后端。可显式指定 `--offline-cpu`，对比时两版应使用相同的后端。

省略 `--suite` 时两组都会运行。各组的采样单位不同，分别比较耗时。缺图、按钮不符、计时轮漏按或多按都会让回放失败。

## 常用回放模式

在仓库根目录执行 `build/worker-tests/Ninja3Worker.Tests.exe --mode <模式>`。按案例传入 `--repository .` 和 `--assets <识别资源目录>`。

| 模式 | 用途 |
| --- | --- |
| `verify` | 断言慢识别、慢 OCR、GC、慢 SDK、换场、撤回、期限和释放失败的边界。 |
| `verify-ocr` | 用 `--repository` 和 `--assets` 回放本地 20 组 OCR 证据，核对文字及日期、费用的独立位置；缺少私有证据时报告跳过。 |
| `verify-regional-boss-progress` | 验证地区首领成功次数跨进程保存、重复结算去重、失败不计、每日10次上限与05:00重置。 |
| `verify-regional-boss` | 用 `--repository` 和 `--assets` 回放地区聊天加入卡及失效卡，验证真实OCR文字和当前画面复核。 |
| `verify-regional-boss-policy` | 使用用户招募卡、共用悬赏帧及派生成功页回放加入、配队、战斗和计数边界。加 `--settlement-only` 回放 `tests/fixtures/evidence/2026-12-01/regional-settlement/` 的实机地区战败和悬赏胜利，以及 `tests/fixtures/experiments/2026-11-29/family-war-live/152-20-53-47-346.png` 的同款奖励弹窗，验证直接结算、去重和恢复监听。 |
| `verify-regional-boss-scheduling` | 验证地区挂机排在其他任务之后、保留重试顺序、战斗后让出到期任务和日界重排。 |
| `verify-regional-watch` | 用 `--repository` 和 `--assets` 验证实机双模板匹配、首帧模拟点击、满员重试，以及失败提示后停点。MuMu 原帧保存在本地 `tests/fixtures/experiments/2026-11-30/`，包括 `regional-boss-missed/live-card.png`、`regional-boss-followup/instance1-175617.png`、`regional-boss-followup/room-join-failed.png` 和家族邀请负例 `family-invite-misrecognition/instance1-172911.png`。原图不提交。 |
| `verify-preset` | 用 `--before`、`--after` 回放弹窗出现和消失的证据，断言恰好一次触控。 |
| `verify-invite` | 用 `--home`、`--invite` 回放邀请，验证按来源和等级接受或拒绝。 |
| `verify-activity-settlement` | 用 `--activity` 指定回放场景，例如 `bounty`、`intelligence-match` 或 `task-navigation`，复核活动动作、结算或跨活动返回。 |
| `verify-output` | 模拟消费者停止读取大截图，验证决策回调、计数和退出的输出顺序。 |
| `verify-hayabusa` | 检查板型目录与动作时序，指定 `--recording` 可以复核逐帧轨迹。 |
| `verify-xumi-combat` | 指定 `--runs` 回放须弥的战斗、编队与日常页面。 |
| `verify-bounty-battle` | 依次回放地面、绳索和 Boss 画面，在模拟触控上检查滑步、撤回和技能。 |
| `verify-activity-settlement --activity bounty-coin-movement` | 用两台实例的地面帧检查进入低位币带时撤回跳跃、离开后恢复滑步及上绳后释放触点。 |
| `verify-activity-settlement --activity bounty-ninjutsu` | 比对未满、充满和分段忍术画面，复核首段与后续冰羽的实际点击位置。 |
| `verify-activity-settlement --activity hall-invite` | 重放集会所里好友邀请逐渐出现的连续画面，检查同意和进队交接。 |

## Python 与 Windows 验证

在项目根目录运行便携 Python 测试。

```powershell
python -m tools.testing.run_portable_tests
```

这些测试覆盖任务规划、活动状态机、实时帧与动作计划、取消、预算组合选牌、未知卡证据归档、策略及模拟输入，无需游戏素材和模拟器。

Windows 提交验证使用 `python -m tools.testing.verify`。它编译 NinjaTouch，将 Worker 和测试程序分别发布到 `build/core-worker/`、`build/worker-tests/`，运行 xUnit、帧循环、慢输出、家族深渊调度和模拟 SDK 回归，再运行便携 Python 测试和原生输入协议模拟测试。插件检查覆盖替换、拒绝与卸载，并针对这个 Worker 编译、绑定全部活动 DLL，输出到 `build/core-activities/<Worker MVID>/`。

GitHub Actions 还运行 `python -m tools.testing.lint_csharp`、`python -m ruff check src tests tools` 和 `python -m tools.build.check_assets --tracked-only`。从准备开发环境到打包验收的步骤见[开发指南](../CONTRIBUTING.md)。

`python -m unittest discover -s tests -t . -q` 是本地完整回归入口。历史回放所需的截图和记录放在 `tests/fixtures/`，从旧 `data/` 恢复时保留其下的相对路径（例如 `data/evidence/...` 改为 `tests/fixtures/evidence/...`）。这些本地证据以及游戏识别模型不随公开仓库分发，也不依赖当前 `data/`。缺少证据时，不能把完整回归失败当成核心逻辑回归，也不能宣称完整套件已通过。

训练所过渡测试按固定 45 秒期限检查；原生延迟指令按各自执行窗口、循环计数按明确周期边界检查，避免混入下一周期。避障、绳索登板与稳定上分仍需实机验证。

## S 级悬赏的三帧回放

`bounty_s_115602` 使用 2026-11-19 11:56 录制的悬赏大厅、任务列表和订单界面。三张 PNG 保存在私有素材库，公开源码保存[逐帧 SHA-256 和四次预期点击](../tools/testing/fixtures/bounty_s_115602.json)。参与公开核心测试只需检出源码。需要重放这一批画面的协作者，请用已获私有库读取权限的 GitHub 账号登录 `gh`。[固定版本下载](https://github.com/aoguanhai-shanyin/ninja3-assistant-fixtures/releases/tag/bounty-s-115602-v1)

在新检出的项目根目录运行以下 PowerShell。ZIP 解压后，固定输入位于 `tests/fixtures/runtime/daily-cleanup/runs/20261119-115602-176300-bounty-S/`。已有这三张图时可直接运行回放。

```powershell
$tag = 'bounty-s-115602-v1'
$pack = "build/fixture-packs/$tag.zip"
gh release download $tag --repo aoguanhai-shanyin/ninja3-assistant-fixtures --pattern "$tag.zip" --dir build/fixture-packs
if ($LASTEXITCODE) { throw '下载失败，请检查私有素材库读取权限' }
if ((Get-FileHash -LiteralPath $pack -Algorithm SHA256).Hash -ne '9B97D08BA6F0AEA96D45FF53185C9C40645CE564017EBD672DF79DCE1E8D3A3E') { throw '素材包 SHA-256 不符' }
Expand-Archive -LiteralPath $pack -DestinationPath .
```

先运行上文的 Windows 验证生成当前源码对应的 Worker，并准备[识别资源](../assets/README.md)。示例从现有发布包读取资源，其中需包含 S 级悬赏模型、模板和 OCR 资源。本例使用 Windows ML GPU，通过模拟触控执行。

```powershell
python -m tools.testing.verify_daily_worker --tasks bounty_s_115602 --worker build/core-worker/Ninja3Worker.exe --assets dist/Ninja3Assistant/worker/assets
```

成功时，`passed` 为 `true`。前三次点击打开任务并进入列表，首次抢队点击 `(401,307)`。后续复用列表帧并叠加本地提示模板，验证同一队伍连续点击、解散或已开战后才刷新，以及加入成功后不再点击。旧用例 `--tasks bounty_s` 对应另一次 14:47 的录制，首次抢队预期为 `(382,307)`，需要该批次的原始三帧。
