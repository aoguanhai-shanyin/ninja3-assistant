# 忍3助手：工作约定与目录规范

从 [Agent 开发与验证流程](CONTRIBUTING.md) 开始。指定单个活动时，用[活动调试索引](docs/ACTIVITY_DEBUGGING.md)查活动 ID、源码、离线回放和实机参数。修改 Python 工具或 WinUI 时，再读 [src/AGENTS.md](src/AGENTS.md) 或 [winui/AGENTS.md](winui/AGENTS.md)。

## 开发与提交检查

- 修改前运行 `git status --short`，保留已有未提交工作。目录整理限于文件布局，移动前查引用，改动后核对链接、入口、资源和发布包。
- Windows 使用 PowerShell，优先使用 `rg` 检索。通过引号或参数数组传递含空格的路径。
- 在项目根目录用 Python 3.12 运行 `python -m venv .venv` 创建环境，然后用 `.\.venv\Scripts\Activate.ps1` 激活。日常检查使用 `python -m pip install -r requirements-lint.txt -e .`。需要构建完整程序时使用 `python -m pip install -r requirements-dev.txt -e .`。

| 检查 | 命令与范围 |
| --- | --- |
| Python lint | `python -m ruff check src tests tools` 检查运行代码、测试和工具。 |
| C# lint | `python -m tools.testing.lint_csharp` 构建 x64 Release 解决方案，执行编译和静态分析门控。 |
| 公开资源 | `python -m tools.build.check_assets --tracked-only` 核对随源码分发的资源。 |
| Windows 验证 | `python -m tools.testing.verify` 构建 Worker、C# 测试程序和 NinjaTouch，运行 xUnit、帧循环、慢输出、调度和模拟 SDK 回归，校验活动 DLL 的加载和绑定，并运行 Python 核心与原生协议测试。 |

- 在 Git for Windows 中，先用 `git config --get core.hooksPath` 查看已有配置，并检查现有本地钩子。确认所需钩子已保留后，运行 `git config --local core.hooksPath .githooks` 启用本仓库的 `pre-commit` 钩子。钩子检查暂存差异中的空白错误，并用 Ruff 检查 `src/`、`tests/` 和 `tools/` 中暂存的 Python 内容。
- GitHub 的 `Core tests` 工作流在推送和拉取请求时运行上述 lint 和 Windows 验证。按改动补做私有素材回归、WinUI 或实机检查，并报告实际通过、未通过及因环境缺失无法执行的检查。
- 重构前后运行同一组相关检查，区分已有失败和本次改动引入的回归。

## 当前入口

- 用户启动：项目根目录 `启动助手.cmd`。
- 正式包位于 `dist/Ninja3Assistant/`。启动脚本优先打开托盘宿主 `Ninja3AssistantHost.exe`，宿主管理 Worker 并打开 WinUI 主窗口 `Ninja3Assistant.exe`。
- 整包包含 WinUI 和托盘宿主、托管 Worker 及其 .NET 11 运行时、识别资源 `worker/assets/` 和独立诊断工具 `NinjaTouch.exe`。
- 根目录 README 只保留当前使用、构建、验证和目录入口。历史实验说明放 `docs/`。

## 目录职责

| 位置 | 用途 |
| --- | --- |
| `src/ninja3_assistant/` | Python 工具和历史回放库，使用绝对包导入 |
| `worker/` | .NET 11 Worker 源码，活动、设备、调度、运行时等按[目录职责](docs/DIRECTORY_LAYOUT.md)分组 |
| `winui/` | Windows 界面源码，`bin/`、`obj/` 为生成文件 |
| `assistant_host/` | 托盘、界面重连、Worker 进程生命周期和控制通道 |
| `native_touch/` | 独立 C++ NinjaTouch 诊断程序源码、协议文档、原生构建入口 |
| `assets/` | 固定运行资源、清单和 OCR 脚本；自研且可分发的资源纳入 Git，游戏派生模板和训练权重在本地准备 |
| `configs/` | 项目配置；用户本地设置不混入源码 |
| `tests/` | 自动化测试；读取固定证据，不得启动正式游戏任务 |
| `tests/Ninja3Worker.Tests/` | C# xUnit 工程，引用 `worker/Ninja3Worker.csproj`。活动回放放在 `Replays/`，模拟设备放在 `Devices/` |
| `tests/fixtures/` | 本地固定回放、训练及诊断输入，从 `data/` 归档时保留相对目录。已共享的 S 级悬赏固定帧见[回放说明](tests/README.md#s-级悬赏的三帧回放) |
| `tools/` | 构建、离线分析、诊断和显式实测工具；导入工具不得自动操作游戏 |
| `docs/` | 架构、目录说明、历史记录 |
| `build/` | 可再生的编译缓存、打包中间产物、构建日志 |
| `dist/Ninja3Assistant/` | 唯一当前完整发布包，Worker 与运行资源位于 `worker/` |
| `data/runtime/` | 当前程序运行日志和截图，按活动/运行时间分目录 |
| `data/evidence/YYYY-MM-DD/` | 本轮采集的复现图和验证结论，作为固定输入前归档 |
| `data/experiments/` | 临时分析、对照图和实验产物，按主题/日期分目录 |
| `D:/CodexArtifacts/` | 大体积实测录像、逐帧记录；在本项目中保留索引 |

历史 `hayabusa-*`、`intelligence-simulation`、`weekend-race` 捕获按原相对目录在 `tests/fixtures/` 准备。旧发布路径的兼容联接不代表另一份当前版本。

根目录不新增截图、录像、日志、临时 JSON、带日期的发布包。`data/` 不再新增 `publish-*` 或打包缓存。新实验必须先选定输出子目录。

`data/` 不放固定依赖。回放、测试和诊断需要复用的固定证据放在 `tests/fixtures/`，能公开分发的合成输入随测试或工具维护。清理 `data/` 前先归档仍需留存的本轮记录，避免丢失临时产物和未归档证据。

## 运行架构边界

- `worker/Scheduling/DailySequence.cs` 管理任务选择、开放时段、优先级和重试。各活动负责识别游戏结果和提交进度。
- `worker/Navigation/GameScreen.cs` 和各活动的页面对象描述场景、控件与动作。`worker/Navigation/GameScreen.Navigation.cs` 集中定义日常页面的共用入口，任务通过 `screen.Find` 或 `screen.Tap` 使用具名控件。
- `worker/Runtime/FrameLoop.cs` 负责最新帧传递，`worker/Runtime/TouchLoop.cs` 校验代次和期限。`worker/Device/NativeTouchDevice.cs` 在 Worker 内直接调用 MuMu SDK，复用采集连接和 SDK 锁。
- 连续移动可以提前提交最多 3 秒；新帧可修改或撤回。暂停、停止和场景退出必须释放手指、取消剩余计划，旧帧不能恢复已撤回动作。
- 异常保留未完成状态，交给 Plan 重试；不能把异常当任务完成，或直接结束全部任务。
- 日常只看进度、领取状态和完整滚动扫描结果，不依赖固定任务类型。三项均确认领取才结束；有未完成项就继续打，结算后复查。

## 画面识别与 WinML

非必要不用 OCR。固定页面、按钮、状态和提示优先用小范围模板或颜色规则识别，不为这些控件增加 OCR 回退。只有题目、玩家名、悬赏剩余次数等必须读取动态文字或数字时才用 OCR，并尽量裁到所需区域。

| 场景 | 识别方式 |
| --- | --- |
| 情报模拟战卡牌头像 | WinML 批量匹配 |
| S 级悬赏徽记 | 每日 S 级用等价的局部 OpenCV 模板匹配，反打保留 WinML |
| 隼白自动战斗 | WinML 检测攻击、定位玩家，以及备用的攻击颜色分割 |
| Boss 调试 | WinML 分割红色攻击特效 |
| 普通悬赏等级、固定按钮和弹窗 | 优先用小范围 OpenCV 模板匹配和颜色规则 |
| 须弥幻境的入口、编队、装备与日常进度 | 局部模板与 OnnxOCR，战斗复用实时内核 |
| 答题、商品名称、活动文字和“游戏有更新”的重启提示 | C# OnnxOCR（PP-OCRv6 small），按任务规则校验识别结果 |

- 正式 Worker 的 ONNX 会话统一通过 `worker/Vision/WinMlSession.cs` 创建。GPU 目前经由 Windows ML 加载已安装的 TensorRT RTX 提供程序。只在调用方明确允许的场景使用 CPU，离线回放可显式选 CPU。
- OnnxOCR 明确使用 CPU；首次加载和预热在启动帧循环前完成。日常 OCR 空闲 20 秒后释放会话，下一次加载和预热在 OCR 后台线程完成，不阻塞帧循环。GPU 的小图及缓存重载正确性未通过，不能直接启用。OCR 模型与字典位于 `assets/ocr/ppocrv6-small/`，通过 `python -m tools.models.stage_ocr_models` 准备。
- 批量识别或高频战斗检测适合评估 WinML。新增模型前用相同实测帧对照识别结果、首次加载和稳定运行耗时，确认对实际流程有收益。耗时的加载和预热应避开实时帧循环。
- 查找入口、滚动方向、购买确认、领取判断、维护和重试由任务流程处理。根据截图和日志修复状态判断与退出条件。
- 客户端更新弹窗优先于背景任务处理。“游戏有更新”沿用文字识别，点击“重启客户端”。“确认更新”用局部模板匹配标题、“需要下载”和右侧“确定”，在新帧复核后点击一次。下载期间等待，回到游戏后继续未完成的任务。

## 游戏实测

1. 实测前核对运行进程，确认旧 Worker 已退出，每轮只保留一个输入控制者。游戏画面和输入统一使用 MuMu SDK；正式 Worker 由 C# 直接调用，独立 Python 诊断使用 C++ NinjaTouch。ADB 仅用于只读诊断。
2. 优先通过 `tools/diagnostics/assistant_control.py` 的 JSON 行或本机 HTTP 接口启动、暂停、继续、停止、读状态和截图。接口未覆盖的必要界面检查可使用 Computer Use。游戏采集与游戏输入遵循上一条。
3. 移动动作先在训练所隔离验证，再按用户已有授权接入活动。不要用正式积分局反复猜参数。训练所工具 `tools/diagnostics/verify_skate_kernel.py` 支持 3 秒计划、途中撤回、替换和测试后暂停。
4. 通过连续画面确认角色动作、场景和实际进度。分别报告采集频率、识别频率、输入时序和游戏效果。稳定避障和上分需要各自的实测证据。
5. 界面默认显示游戏窗口；隐藏仅由用户选项控制。游戏弹出悬赏邀请后，按来源、等级和用户设置决定同意或拒绝，不限制所在页面。确认不符合配置的邀请应拒绝，不能只收起遮挡。自建悬赏队伍人数不足时等待约 45 秒。加入其他队伍后，等待最多 60 秒开战，再尝试其他队伍。

实测已获授权时，在项目根目录的第一个终端启动本机服务。按实际情况替换 MuMu 目录、实例编号和要验证的 Worker 路径。

```powershell
python -m tools.diagnostics.assistant_control --folder '<MuMu安装目录>' --index 1 --worker dist/Ninja3Assistant/worker/Ninja3Worker.exe --serve
```

在第二个终端按需逐条操作。以下示例只启动邮件奖励，会在游戏中领取可领邮件。等状态进入运行中再截图，暂停后核对状态再恢复。换活动前先查[活动调试索引](docs/ACTIVITY_DEBUGGING.md)。

```powershell
python -m tools.diagnostics.assistant_control --command start --mode run --daily-tasks mail
python -m tools.diagnostics.assistant_control --command status
python -m tools.diagnostics.assistant_control --command screenshot
python -m tools.diagnostics.assistant_control --command pause
python -m tools.diagnostics.assistant_control --command status
python -m tools.diagnostics.assistant_control --command resume
python -m tools.diagnostics.assistant_control --command stop
python -m tools.diagnostics.assistant_control --command exit
```

服务只监听 `127.0.0.1`。截图默认保存在 `data/runtime/assistant-control/`，可用 `--output` 指定一个新的 PNG 文件。实测结束后停止 Worker 并退出控制服务，窗口可见性沿用用户选项。

## 按改动补充验证与构建

- 快速回归按改动领域运行对应测试。只跑无需素材的核心 Python 测试时使用 `python -m tools.testing.run_portable_tests`。本地截图、模型与历史数据齐备时，运行 `python -m unittest discover -s tests -t . -q` 做完整回归。遇到失败先定位原因，保持测试断言与预期行为一致。
- C# 测试用 `dotnet test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release`。回放使用固定画面和模拟输入，按活动选择命令见[活动调试索引](docs/ACTIVITY_DEBUGGING.md)。
- 单独构建 C++ 使用 `cmd /c native_touch\build.cmd`，输出 `build/ninja-touch/NinjaTouch.exe`。
- 完整构建前检查 `assets/asset-manifest.json` 列出的本地资源。用 `tools/build/build_assistant.ps1 -StageOnly -Python <python.exe>` 生成候选包。脚本校验测试程序所用的 `Ninja3Worker.dll` 与候选包一致后运行 `verify` 和 `verify-output`，并记录整包文件与源码哈希。切换 `dist` 时先退出旧助手，再用同一脚本的 `-Promote` 指定已验收的候选目录。

## 公开仓库边界

- 不提交游戏原始素材、训练权重、账号截图、录像、模拟器配置、个人路径、运行记录或发布二进制。
- 游戏识别资源由使用者自行准备，文件清单见 `assets/asset-manifest.json`。
- 保留原始实测记录和模型来源，目录整理时核对依赖这些证据的测试和模型清单。

## 包与路径

- 发布包的识别资源位于 `worker/assets/`。Python 工具通过 `ninja3_assistant.paths` 解析源码树及资源目录。
- 正式 Worker 入口为 `dist/Ninja3Assistant/worker/Ninja3Worker.exe`。Python 的 `python -m ninja3_assistant` 与 `ninja3-worker` 通过 `src/ninja3_assistant/entrypoints/published.py` 向该程序转交参数、标准输入输出和退出码。
- 工具按 `python -m tools.<分类>.<工具名>` 运行，测试按领域放入对应包。
