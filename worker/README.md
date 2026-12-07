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

本地素材齐备时，`python -m tools.testing.verify_daily_worker --tasks monthly` 用匹配所选 Worker 的测试程序和模拟触控回放月签案例。省略 `--tasks` 会运行该工具已登记的日常案例。其他模块的回放命令和实测参数见[按活动调试](../docs/ACTIVITY_DEBUGGING.md)。从开发到验证、打包的步骤见[开发指南](../CONTRIBUTING.md)。

`tools/testing/verify_worker_identity.ps1 -Release dist/Ninja3Assistant -Image <截图>` 使用发布包的 Worker 验证 Windows 包标识和中文 OCR，随后注销临时包。

离线回放用 `--repository <目录>` 指定包含 `tests/fixtures/` 的根目录，识别资源仍由 `--assets` 指定。截图、账号相关样例和录制日志只在本地留存，清理 `data/` 不会移除这些回放输入。

## 独立更新 C# 活动策略

每个活动标识可以安装一个 DLL。同一实现支持多个标识时也可分别发布，例如普通悬赏 `bounty`、S 级 `bounty_s` 和受邀悬赏 `bounty-invite`。构建工具的帮助列出完整标识，`SOURCES` 表列出每个 DLL 包含的 C# 文件相对于 `worker/` 的路径。源码分组见[目录规范](../docs/DIRECTORY_LAYOUT.md)。

```powershell
python -m tools.build.build_activity --help
python -m tools.build.build_activity mail
python -m tools.build.build_activity mail --install
python -m tools.build.build_activity --all
```

默认目标是 `dist/Ninja3Assistant/worker/Ninja3Worker.exe`。使用 `--worker <exe>` 可针对候选包编译，`--dotnet <exe>` 可指定 .NET 11 SDK。已校验的 DLL 默认写入 `build/activities/<id>.dll`。针对不同 Worker 构建时，可用 `--output-dir <目录>` 分开保存。Windows 核心验证使用 `build/core-activities/`。`--install` 原子替换当前用户的 `%LOCALAPPDATA%/Ninja3Assistant/activities/<id>.dll`，该用户运行的所有实例都可以读取它。DLL 以 Worker 的权限执行，应使用自己构建或信任的代码。

Worker 在每次创建活动时检查对应文件，校验活动标识、宿主程序集的 ModuleVersionId、依赖及 `Create` 工厂签名，再切换到新版本。已开始的战斗、停驻待恢复的任务和已提交的输入计划继续由原活动处理。独立战斗模式在下一次启动该模式时加载。坏文件或不兼容的版本会在状态日志中报告，当前进程沿用最近成功加载的版本；新进程可以使用内置版本。删除覆盖文件可在下一次创建任务时恢复内置版本。策略开始执行后的业务异常仍由任务原有重试逻辑处理。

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
| `rank-probe` | 用 `--image`、`--x`、`--y` 指定 S 级徽记区域。可指定 `--require-gpu` 或 `--cpu`。 |
| `ocr-probe` | 用 C# OnnxOCR / CPU 读取 `--image`，`--assets` 指向资源目录，`--words` 输出字符位置；可通过 `--require-package-identity` 验证包标识。 |
| `run --daily-tasks <任务>` | 串行执行指定日常。可传多个任务 ID，例如 `monthly limited house`。 |
| `run` | 执行显式选择的日常和活动。逆袭悬赏使用 `--reverse-bounty-enabled`，清理自有 S 级召令使用 `--daily-tasks bounty_order`，两者默认关闭。 |
| `confirm-preset` | 在所选实例仅处理当前的默认悬赏方案确认弹窗。 |
| `training-probe` | 从当前画面进入隼白训练所，提交并撤回一次滑步计划。传入 `--measure-combat` 可单独测量最多 90 秒的战斗采集、识别和即时按下延迟。 |
| `bounty-board-probe` | 回放列表，输出筛选、队伍按钮和入队提示。可用 `--frames 40` 记录重复识别耗时。 |
| `hayabusa-attack-probe` | 在离线画面中读出攻击类别、范围及置信度。可用 `--cpu` 对照。 |
| `intelligence-screen-probe` | 回放情报模拟战界面，读取阶段、卡位以及确认存在的控件。 |
| `xumi-screen-probe` | 回放须弥幻境界面，读取双队队首状态、难度和结算按钮。 |
| `weekend-screen-probe` | 回放竞速界面，使用一次模板模型推理输出场景和障碍。 |

查看 [活动调试索引](../docs/ACTIVITY_DEBUGGING.md) 可从策略 DLL 标识找到对应的 `run` 参数。例如家族首领的 DLL 标识是 `family-boss`，日常任务参数是 `--daily-tasks family_boss`。

`observe` 和 `video-probe` 可加 `--player`。Worker 在进入帧循环前预热隼白玩家定位模型，并通过 `screen.Player` 返回玩家位置。隼白场景调试与离线预览还加载攻击检测模型，使用 `screen.Attacks` 返回同帧攻击范围。CPU 对照仅用于离线诊断。

`HayabusaVisionSession.LoadAsync` 为当前隼白任务或回放加载并预热角色和攻击模型。退出任务时，控制循环先撤回触控，等采集和识别线程结束后释放该会话。暂停保留会话，便于沿用原进度。其他 Boss 可以用同样的会话边界接入共用帧循环和触控。

隼白砸地板一、二式和手里剑四式的教学时序来自原片的按键反馈。确认板型和起手后，`HayabusaTimedDodge` 按 QPC 时间推进，只提交即将执行的单次按键。用测试程序的 `--mode verify-hayabusa --timed-touch` 检查作用于触控循环的完整时序和撤回。

隼白受伤日志默认关闭。仅调试时给 Worker 的 `hayabusa` 或 `hayabusa-debug` 加 `--debug-hit-log`；`hayabusa-debug` 仍只观察，不发送战斗动作。检测在低优先级线程执行，只复制玩家附近的像素；检测线程或输出繁忙时舍弃调试数据，日志不保证逐帧完整。`hayabusa_hit` 包含角色、板型、绳位、近期实际按下的躲避键、画面坐标、采集帧号、QPC 与频率。用测试程序的 `--mode verify-hayabusa --debug-hit-log` 检查离线日志。

输出为 UTF-8 JSON 行。采集、推理等待、推理、决策、触控等待和 SDK 指标使用同一 QPC 时钟。即时动作延迟和定时动作的迟到量分别统计，OCR 指标单列。运行时可发送 `{"command":"screenshot"}` 读取所选实例的新帧。
