# .NET 11 帧驱动 Worker

从仓库根目录使用 .NET 11 SDK 构建。Worker 的 C# 采集和触控直接调用 MuMu SDK，共享连接和 SDK 锁。整包中的独立 NinjaTouch 诊断程序另需 Visual C++ x64 工具链构建。

```powershell
dotnet publish worker/Ninja3Worker.csproj -c Release -o build/ninja3-net11/worker
dotnet publish winui/Ninja3Assistant.csproj -c Release -p:Platform=x64 -p:PublishReadyToRun=false -o build/ninja3-net11/winui
dotnet test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release
```

使用 `tools/build/build_assistant.ps1 -DotNet <dotnet.exe> -Python <python.exe>` 构建和验证整包。正式 Worker 位于 `dist/Ninja3Assistant/worker/Ninja3Worker.exe`。Python 构建环境用于准备本地模型及模板。WinUI 的设置使用 `settings-v2.json`，Worker 按实例保存版本化进度。

Worker 从 MuMu 的已安装应用中识别 `com.pandadastudio.ninjamustdie3` 及以该包名加点为前缀的 Android 渠道包，启动和截图使用同一个实际包名，不依赖模拟器实例名称。只装一个渠道时自动选中。同一实例装了多个渠道时，请先把要使用的游戏切到前台。

正式运行（`--mode run`）可通过 `--work-fps`、`--regional-watch-fps`、`--combat-fps` 指定采集帧率。三者默认分别为 1、20、60，范围为 1–60 的整数。运行指标中的 `targetCaptureHz` 是当前目标，`captureHz` 是统计窗口内实测采集频率。独立调试和离线回放保留各自的采集节奏。

断线重连默认开启。确认网络提示和按钮后自动重试，连续失败时重试间隔从 6 秒逐步增加到 60 秒。在「通用设置」取消勾选「断线重连」，或在 `--mode run` 中传入 `--no-auto-reconnect`，脚本会保留网络弹窗并等待手动处理。单次诊断 `--mode confirm-network` 仍需单独执行。

本地素材齐备时，`python -m tools.testing.verify_daily_worker --tasks monthly` 用匹配所选 Worker 的测试程序和模拟触控回放月签案例。省略 `--tasks` 会运行该工具已登记的日常案例。其他模块的回放命令和实测参数见[按活动调试](../docs/ACTIVITY_DEBUGGING.md)。从开发到验证、打包的步骤见[开发指南](../CONTRIBUTING.md)。

`tools/testing/verify_worker_identity.ps1 -Release dist/Ninja3Assistant -Image <截图>` 使用发布包的 Worker 验证 Windows 包标识和中文 OCR，随后注销临时包。

离线回放用 `--repository <目录>` 指定包含 `tests/fixtures/` 的根目录，识别资源仍由 `--assets` 指定。截图、账号相关样例和录制日志只在本地留存，清理 `data/` 不会移除这些回放输入。

## 采集调度与恢复

托盘宿主根据实际运行、未暂停的新版日常 Worker 分配错开的采集时段。单实例使用原配置。多开时，普通工作帧率上限为 `max(1, floor(60 / (活跃实例数 + 战斗实例数)))`，只降低高于上限的工作帧率。挂机、战斗和短时间的即时响应沿用各自的帧率。挂机帧率继续使用 `--regional-watch-fps` 和指标名 `regionalWatch`，适用于地区首领监听以及普通 S 和逆袭 S 悬赏列表刷新。周末活动从识别轮换到结算都使用 `--combat-fps`。退出或暂停后会重新分配。旧 Worker 仍能上报基础指标。

`metrics.live` 是最近两次采样之间的采集、识别频率及进程资源用量，首次 CPU 样本为空。原有顶层频率和耗时分位数仍按全程计算。采集、排队、识别、决策、SDK 调用是不同的采样分布，不能直接相加得到总耗时。即时输入延迟用 `touch.immediateLatency`，定时计划的迟到量用 `touch.scheduledLateness`。未采到的耗时显示为横线。

邮箱和雪落菜单在按下确认后短暂提高帧率，仅在同代次的两个新帧都确认预期页面后提前继续。领取、支付、战斗和结算仍需各自的确认条件。导航长时间未知时刷新证据，只对已重新确认的安全返回控件做有限重试。超时将未完成任务交回调度器。原有任务进度文件及保存规则保持不变。

日常任务遇到截图失败会立即撤销触控并丢弃旧帧。中断超过 250 毫秒后，脚本逐步降低重试频率，超过两秒后每秒重试一次。此时需要重新核对游戏显示屏，并在同一次运行中连续取得两帧有效画面才恢复操作。连续失败达到 60 秒会报告原因并停止输入，诊断工具保留原有 8 秒期限。此过程不重开模拟器，也不重新执行整组任务。

## 离线异常回放

正式日常 Worker 在 `%LOCALAPPDATA%\Ninja3Assistant\incidents\<实例编号>-<目录摘要>\` 中按实例保存 `.n3case`。这是 ZIP 文件，包含 `case.json`、触发帧，以及可用的前后帧。记录中含有最近的状态、实际按下坐标、帧序号、策略版本和性能指标。模板查询保留最后 16 项的阈值及命中坐标，只在获得实际相关系数时记录分数。采集缓冲区被复用前复制少量样本，编码和落盘在后台执行。每个实例同时最多写入一份，常规异常在 30 秒内最多记录一次。每个实例保留最新的 10 份且总计不超过 64 MiB，需长期保存的用例请另存。

在仓库根目录用新 Worker 运行以下命令。用运行记录里的实际路径选择要复查的文件。

```powershell
$worker = '.\dist\Ninja3Assistant\worker\Ninja3Worker.exe'
$case = Get-ChildItem -LiteralPath "$env:LOCALAPPDATA\Ninja3Assistant\incidents" -Filter '*.n3case' -Recurse -File |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
& $worker --mode incident-replay --case $case.FullName
```

回放只识别图片，不连接模拟器，不发出输入。根据任务选择通用导航、邮件、商店、家族首领、地区首领、悬赏、雪落单人或多人识别。它会对比场景和候选位置，结果变化、图片哈希不符或无法建立识别基准时返回非零退出码。默认基准由保存时的识别器生成，可能包含原有误判。已核实触发帧是首领门时，可追加 `--expect Portal` 单独断言该帧的新场景，其余帧仍对照原基准。完整活动流程、输入时序和真实游戏效果另行验证。

## 独立更新 C# 活动策略

每个活动标识可以安装一个 DLL。同一实现支持多个标识时也可分别发布，例如普通悬赏 `bounty`、S 级 `bounty_s` 和受邀悬赏 `bounty-invite`。构建工具的帮助列出完整标识，`SOURCES` 表列出每个 DLL 包含的 C# 文件相对于 `worker/` 的路径。源码分组见[目录规范](../docs/DIRECTORY_LAYOUT.md)。

```powershell
python -m tools.build.build_activity --help
python -m tools.build.build_activity mail
python -m tools.build.build_activity mail --install
python -m tools.build.build_activity --all
```

默认目标是 `dist/Ninja3Assistant/worker/Ninja3Worker.exe`。使用 `--worker <exe>` 可针对候选包编译，`--dotnet <exe>` 可指定 .NET 11 SDK。已校验的 DLL 默认写入 `build/activities/<id>.dll`。针对不同 Worker 构建时，可用 `--output-dir <目录>` 分开保存。Windows 核心验证使用 `build/core-activities/<Worker MVID>/`。DLL 以 Worker 的权限执行，应使用自己构建或信任的代码。

新版 `--mode activity-abi` 会报告 `activity-layout` 为 `mvid-v1`。`--install` 按宿主程序集的 ModuleVersionId 将文件原子替换到 `%LOCALAPPDATA%/Ninja3Assistant/activities/<MVID>/<id>.dll`。同一用户的同一构建共享覆盖，上一份可用策略保存在对应的 `previous/` 目录。旧 Worker 仍用平铺目录。新 Worker 未指定版本时也可加载兼容的平铺 DLL。

新建活动时会检查活动标识、宿主版本、依赖以及 `Create` 工厂签名。已开战和停驻的活动继续用原对象。若新版覆盖损坏，运行中的进程继续使用已加载的可用版本，冷启动时尝试上一份兼容覆盖，再回到内置版本。业务错误依旧通过活动调度重试。

用 `python -m tools.build.build_activity mail --versions` 查看冷启动选择及哈希，或用 `--all --versions` 列出全部活动。将单活动命令的 `--versions` 替换为 `--rollback` 可校验并切回前一份覆盖，换成 `--builtin` 可指定内置版本并屏蔽旧平铺文件。隔离验证请使用 `--activity-directory <临时目录>`。

调度、帧、触控、识别模型与跨程序集的进度类型由 Worker 提供，活动可替换自己的 C# 流程和包内辅助代码。新增活动时，在 [Activities/Activities.cs](Activities/Activities.cs) 注册标识和强类型 `Create` 工厂，将实现路径加入构建工具的 `SOURCES`，调度入口通过注册的工厂创建实例。`--all` 会比对两侧标识，并逐一编译和绑定。

升级 Worker 后，需对新的发布包重新编译本地覆盖。离线验证单个已编译文件可运行：

```powershell
dist/Ninja3Assistant/worker/Ninja3Worker.exe --mode verify-activity --activity mail --plugin build/activities/mail.dll
```

## 游戏界面 API

识别层在当前帧生成 `GameScreen`。策略可以查询场景、检查指定控件，或按当前帧提交对控件的点击。模板、坐标和阈值位于 `GameScreenReader`。

```csharp
if (screen.Is(GameScene.Battle) && shouldJump)
    screen.Tap(GameControl.Jump, touch);
```

`Tap` 返回是否受理。策略需要在后续画面确认游戏结果。确认换场时调用 `touch.ChangeScene(screen.Frame)`，它会作废当前代次，并在执行新代次的计划前释放旧触点。

## 诊断入口

以下模式由 `Ninja3Worker.exe` 提供。独立 C# 测试程序的 `verify` 和活动回放模式见[测试说明](../tests/README.md#常用回放模式)。

| 模式 | 用途 |
| --- | --- |
| `verify-activity` | 将指定的活动 DLL 绑定到当前 Worker，检查标识、宿主版本和工厂签名。 |
| `verify-boss-profile` | 用候选 Boss 策略版本和模拟输入预检时间线。 |
| `simulate` | 用 C# 模拟触控设备处理 `status`、`metrics`、`pause`、`resume`、`stop` JSON 行命令。 |
| `probe` | 用 `--folder`、`--index`、`--assets` 检查 MuMu 连接和当前场景，输出 WinUI 可读的探测事件。 |
| `observe` | 持续只读采集，支持模拟模式的控制命令和 `screenshot`。 |
| `video-probe` | 对 `--video` 指定的 1280×720 离线视频发送 `{"command":"frame","frame":42,"request_id":7}`，读取场景与控件。 |
| `rank-probe` | 用 `--image`、`--x`、`--y` 指定 S 级徽记区域。输出 OpenCV 的完整模板误差与列表实际判定。 |
| `ocr-probe` | 用 C# OnnxOCR / CPU 读取 `--image`，`--assets` 指向资源目录，`--words` 输出字符位置；可通过 `--require-package-identity` 验证包标识。 |
| `run --daily-tasks <任务>` | 串行执行指定日常。可传多个任务 ID，例如 `monthly limited house`。 |
| `run --daily-tasks arena_gale` | 竞技场疾风每日一局，与 `arena_reward` 领奖分开。只用剩余免费跳关次数和 0 勾玉接力。按下开始后保留当日开局记录，成绩页确认后才记为已结算。中途断线或重启也不会重复开局。 |
| `run --daily-tasks budo` | 第 27 届武道大会参与奖励。按北京时间和分组调度，积分赛仅在参与进度不足时匹配，局后复查。淘汰赛仅检查参与奖励。默认关闭，详细赛程和待实测项见[活动索引](../docs/ACTIVITY_DEBUGGING.md#武道大会)。 |
| `run` | 执行显式选择的日常和活动。逆袭悬赏使用 `--reverse-bounty-enabled`，清理自有 S 级召令使用 `--daily-tasks bounty_order`，两者默认关闭。 |
| `confirm-preset` | 在所选实例仅处理当前的默认悬赏方案确认弹窗。 |
| `training-probe` | 从当前画面进入隼白训练所，提交并撤回一次滑步计划。传入 `--measure-combat` 可单独测量最多 90 秒的战斗采集、识别和即时按下延迟。 |
| `bounty-board-probe` | 用 OpenCV 回放普通 S 或逆袭 S（`--reverse`）列表，输出筛选、队伍按钮和入队提示。可用 `--frames 40` 记录重复识别耗时。 |
| `hayabusa-attack-probe` | 在离线画面中读出攻击类别、范围及置信度。可用 `--cpu` 对照。 |
| `intelligence-screen-probe` | 回放情报模拟战界面，读取阶段、卡位以及确认存在的控件。 |
| `xumi-screen-probe` | 回放须弥幻境界面，读取双队队首状态、难度和结算按钮。 |
| `weekend-screen-probe` | 回放竞速界面，使用一次模板模型推理输出场景和障碍。 |

查看 [活动调试索引](../docs/ACTIVITY_DEBUGGING.md) 可从策略 DLL 标识找到对应的 `run` 参数。例如家族首领的 DLL 标识是 `family-boss`，日常任务参数是 `--daily-tasks family_boss`。

`observe` 和 `video-probe` 可加 `--player`。Worker 在进入帧循环前预热隼白玩家定位模型，并通过 `screen.Player` 返回玩家位置。隼白场景调试与离线预览还加载攻击检测模型，使用 `screen.Attacks` 返回同帧攻击范围。CPU 对照仅用于离线诊断。

`HayabusaVisionSession.LoadAsync` 为当前隼白任务或回放加载并预热角色和攻击模型。退出任务时，控制循环先撤回触控，等采集和识别线程结束后释放该会话。暂停保留会话，便于沿用原进度。其他 Boss 可以用同样的会话边界接入共用帧循环和触控。

单局训练使用 `--mode hayabusa --start-training`。Worker 在训练所核对同一卡片的「SS+级 隼白之影」和开始按钮，沿用游戏当前的攻击力、生命值、时限和六星特性设置。比较不同策略前，请记录这些设置。将每局 Worker 的标准输出分别保存为 JSONL，然后运行 `python -m tools.replay.evaluate_hayabusa_run <本局.jsonl>` 查看胜负、受伤日志条数、按键回执和延迟。胜负来自结算页识别，动作次数来自实际按下回执。

十分钟生存实测追加 `--survival-training`。请在训练设置页确认攻击力 140%、生命值 300%、双倍时间和 SS+ 六星特性，并保存参数截图。生存模式保留武器应对临近碰撞。每局单独保存 `worker.jsonl` 和带采集秒数的 `frame-*.png`。运行 `python -m tools.replay.verify_hayabusa_survival --parameters <参数截图.png> --required 3 <第一局目录> <第二局目录> <第三局目录>` 按游戏倒计时逐局核验。读不到最后的零秒时，保留倒计时结束画面供人工复核。武器判断只检查图标中央是否显示冷却数字。

学习策略使用同一训练入口。先在独立 Python 环境安装 `requirements-hayabusa-policy.txt`，在项目根目录运行以下命令。示范观测、攻击轨迹及参数截图均使用本地素材。首个模型从示范按键学起，再在可交互的回放环境中用 PPO 练习躲避。回放按整局留出，用于比较受击和短片段存活时间。

```powershell
python -m tools.models.train_hayabusa_policy clone --demonstrations <示范.npz> --holdout-board <留出板型> --output <初始模型目录>
python -m tools.models.train_hayabusa_policy train --episodes <轨迹目录> --holdout-run <留出局名> --initial <初始模型目录>/bc.zip --demonstrations <示范.npz> --output <模型目录>
python -m tools.diagnostics.train_hayabusa_live --folder <MuMu目录> --index <实例> --worker <Worker.exe> --assets assets --parameters <最高参数截图.png> --checkpoint <模型目录>/policy.zip --output <实验目录> --require-highest-training --shaped-generations 3 --eval-action sample
```

实机按当前模型的动作概率采集两场，依据游戏倒计时、结算和按键回执更新 PPO，然后冻结新权重另开一局验收。首局打满后继续复测，累计三场独立的倒计时归零才结束。每代保留权重、采集轨迹、验收截图与 `progress.json`。在实验目录创建空文件 `pause-after-round` 可在本局结束后暂停，移走该文件并用相同命令重启即可续跑。玩家位置、弹道和绳高来自 Worker，模型在每次决策中选择等待、左键或右键。新忍者上场后继续使用同一策略。

追加 `--evaluate-initial` 可先实测输入的冻结模型。需要复盘漏检时，追加 `--record-policy-frames`，每次决策会同步保存一张 320×130 战场图。原图区域为 `x=0, y=60, w=1280, h=520`。日志里同一帧的序号将图片、识别框、模型动作和实际按下时间对应起来。

上例每局开战前都会打开关卡参数面板，并将当局最高难度存入 `parameters.png`。前三代采集的奖励包含躲避受击反馈，之后只计游戏时间。冻结评估使用预先固定的种子按模型概率出招，若要始终选最高概率动作，可用 `--eval-action greedy`。采集局与验收局分别存档，进度里列出每次验收的游戏秒数和证据。

隼白砸地板一、二式和手里剑三、四式的教学时序来自原片的按键反馈。三式通过首列自下而上的布镖顺序和首镖位移确认起手，再按弹道速度对齐首跳。在绳位和板型得到确认后，`HayabusaTimedDodge` 按 QPC 时间推进，每次只提交即将执行的按键。用测试程序的 `--mode verify-hayabusa --timed-touch` 检查触控时序和撤回。

隼白受伤日志默认关闭。仅调试时给 Worker 的 `hayabusa` 或 `hayabusa-debug` 加 `--debug-hit-log`；`hayabusa-debug` 仍只观察，不发送战斗动作。检测在低优先级线程执行，只复制玩家附近的像素；检测线程或输出繁忙时舍弃调试数据，日志不保证逐帧完整。`hayabusa_hit` 包含角色、板型、绳位、近期实际按下的躲避键、画面坐标、采集帧号、QPC 与频率。用测试程序的 `--mode verify-hayabusa --debug-hit-log` 检查离线日志。

标准输出使用 UTF-8 JSON 行。采集、推理等待、推理、决策、触控等待和 SDK 指标使用同一 QPC 时钟。即时动作延迟和定时动作的迟到量分别统计，OCR 指标单列。运行时可发送 `{"command":"screenshot"}` 读取所选实例的新帧。

## 助手日志

面向用户的消息通过标准输出的 `event` 和 `value` 发送。任务进度用 `status`，恢复和异常回放通知用 `diagnostic`，任务异常用 `error`。把异常堆栈和 SDK 原始输出留给标准错误流。

托盘宿主和独立窗口都将标准错误流写入 `%LOCALAPPDATA%\Ninja3Assistant\logs\worker-<实例编号>.log`，每行附带时间和进程号。文件约 1 MiB 时轮换，保留一份 `.previous.log`。写入失败时继续读取并丢弃本次进程剩余的诊断输出，避免阻塞 Worker。
