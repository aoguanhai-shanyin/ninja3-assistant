# 忍3助手工作约定

先运行 `git status --short`，保留已有改动。Windows 使用 PowerShell，优先用 `rg` 搜索，含空格的路径用引号或参数数组传递。命令默认从仓库根目录执行。

## 按任务选择入口

| 当前任务 | 从哪里开始 |
| --- | --- |
| 准备环境、选择检查或构建候选包 | [开发与验收流程](CONTRIBUTING.md)列出 Python 3.12、.NET 11、Windows SDK、x64 工具链和完整命令。已有环境直接复用。 |
| 新增活动、扩展日常或战斗流程、接入新选项 | 用 [$ninja3-script-dev](.agents/skills/ninja3-script-dev/SKILL.md) 选相近脚本，确认完成条件，再接入调度和回放。 |
| 卡页、错点、漏操作、邀请串场、性能回退、DLL 或发布包未生效 | 用 [$ninja3-activity-debug](.agents/skills/ninja3-activity-debug/SKILL.md) 从日志、`.n3case` 或固定帧复现。需要改流程时再查开发技能。 |
| 指定活动 | 在[活动调试索引](docs/ACTIVITY_DEBUGGING.md)按名称或 ID 定位源码、回放场景和实机参数。只读相关小节。 |
| Python 工具、WinUI 或托盘 | 分别看 [Python 约定](src/AGENTS.md)、[WinUI 约定](winui/AGENTS.md)和[托盘隔离验证](tools/testing/tray_host_fixture/README.md)。 |

## 运行架构边界

- 正式脚本在 `worker/Activities/`。`worker/Program.cs` 解析参数、登记任务。`worker/Scheduling/DailySequence.cs` 负责选择、时段、优先级、交接和重试。活动只在拿到游戏结果后提交对应进度。无法确认时保留未完成状态，让调度器处理重试或暂缓。
- 共用页面与入口在 `worker/Navigation/GameScreen.cs`、`GameScreen.Navigation.cs` 和 `TaskMenuNavigation.cs`。优先用 `screen.Find`、`screen.Tap` 和活动的页面对象。多个活动出现同一现象时先查共享实现和调用方。
- `FrameLoop` 传递最新帧，`TouchLoop` 核对代次和期限。连续移动最多提前计划 3 秒，允许新帧替换或撤回。暂停、停止、换场时释放触点并作废剩余计划，旧帧不得恢复已撤回动作。
- 区分提交动作、SDK 实际按下、游戏响应和业务完成。按活动规定的页面确认结果。情报模拟战要完整滚动扫描，三项都领取才结束日常，有未完成项则继续战斗并在结算后复查。雪落单人看圣物和击杀两行，多人单独核对个人伤害和领奖档位。
- 客户端更新优先于背景任务。“游戏有更新”识别文字并点击“重启客户端”。“确认更新”匹配标题、“需要下载”和右侧“确定”，在新帧复核后只点一次。下载期间等待，回到游戏后继续未完成任务。
- 悬赏邀请可能遮挡任意页面，按来源、等级和用户设置同意或拒绝。收起遮挡不能替代拒绝。自建悬赏队伍人数不足时等待约 45 秒，加入其他队伍后最多等待 60 秒开战。核实队伍归属后再接管战斗。

## 画面识别与 WinML

- 固定页面、按钮、状态和提示优先用局部模板或颜色规则，不加通用 OCR 回退。动态题目、玩家名、商品名和次数等只读所需区域。维护已有识别路径时先核对实际取帧方向、颜色通道和调用场景。
- 普通悬赏与逆袭的 S 级徽记、讨伐鬼族入口和大厅、忍界乱斗菜单与结算用局部 OpenCV。情报卡牌头像、竞速和乱斗战斗控件保留 WinML。隼白用 WinML 检测攻击、定位玩家和备用颜色分割，Boss 调试用 WinML 分割红色特效。须弥入口、编队、装备和日常用局部模板与 OnnxOCR，战斗复用实时内核。
- 正式 ONNX 会话由 `worker/Vision/WinMlSession.cs` 创建。GPU 通过 Windows ML 加载已安装的 TensorRT RTX 提供程序，CPU 仅在调用方明确允许时使用。引入模型前在相同实测帧比较正确性、首次加载与稳定耗时，加载和预热避开实时帧循环。
- OnnxOCR 使用 CPU，GPU 小图和缓存重载正确性尚未通过验证。首次在帧循环前预热，日常 OCR 空闲 20 秒后释放，在后台线程重载。用 `python -m tools.models.stage_ocr_models` 准备 `assets/ocr/ppocrv6-small/`。

## 开发与提交检查

- 按[模块检查表](CONTRIBUTING.md)选命令。修复前后复用同一输入，重构前后运行同组检查。跨活动改动覆盖各个受影响的调用分支。测试只用固定证据和模拟输入，导入工具不得启动游戏。
- C# 定向检查用 `dotnet test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release`。活动回放用 `python -m tools.testing.worker_replay` 核对 Worker 和测试程序的程序集哈希。核对实际断言、跳过项和缺失素材，分开报告离线回放、候选包、实机结果。
- 代码提交前按 `Core tests` 范围运行 `python -m ruff check src tests tools`、`python -m tools.testing.lint_csharp`、`python -m tools.build.check_assets --tracked-only` 和 `python -m tools.testing.verify`。按需补私有素材、WinUI、原生协议回归。纯文档检查链接、示例和涉及的技能。
- 配置 Git for Windows 提交钩子时先查 `git config --get core.hooksPath` 和已有本地钩子，保留必要逻辑后用 `git config --local core.hooksPath .githooks` 启用。钩子检查暂存空白和 `src/`、`tests/`、`tools/` 下暂存的 Python 内容。

## 游戏实测

- 先核对 MuMu 目录、实例编号、现有进程和实际 Worker 路径。只读排查可以先看现有日志和截图。启动输入前确认目标实例旧控制者已退出，每个实例只允许一个输入控制者。不要中断无关会话。
- 游戏画面和输入统一使用 MuMu SDK。Worker 通过 `NativeTouchDevice` 复用采集连接和 SDK 锁，独立 Python 诊断用 C++ NinjaTouch。ADB 仅用于只读诊断。助手控制优先用本机接口，原生界面检查优先 `winapp ui`，必要时使用 Computer Use。窗口可见性沿用用户设置，默认显示。
- 移动先在训练所用 `tools/diagnostics/verify_skate_kernel.py` 隔离验证计划、撤回、替换和暂停。避免用正式积分局猜参数。用连续画面确认角色动作、场景和进度。采集频率、识别频率、输入时序和游戏效果分别报告。
- 以下示例仅用于获准的单活动实测。替换实例、目录和已验收的 Worker 路径。第一个终端启动只监听 `127.0.0.1` 的控制服务。

```powershell
python -m tools.diagnostics.assistant_control --folder '<MuMu安装目录>' --index 1 --worker dist/Ninja3Assistant/worker/Ninja3Worker.exe --serve
```

第二个终端按需逐条执行。`start` 会实际领取可领邮件。等状态进入运行中再截图，暂停后核对状态再恢复。结束本次临时实测后停止该 Worker 并退出服务。截图默认在 `data/runtime/assistant-control/`，可用 `--output` 指定新 PNG。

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

## 当前入口与发布

- `启动助手.cmd` 优先打开 `dist/Ninja3Assistant/Ninja3AssistantHost.exe`。托盘宿主管理 Worker 和 WinUI。唯一当前完整包为 `dist/Ninja3Assistant/`，含 `worker/Ninja3Worker.exe`、.NET 11 运行时、`worker/assets/` 和 `NinjaTouch.exe`。旧路径联接不代表另一份当前版本。
- `python -m ninja3_assistant` 和 `ninja3-worker` 通过 `src/ninja3_assistant/entrypoints/published.py` 转交参数、标准流和退出码给正式 Worker。Python 工具用绝对包导入与 `ninja3_assistant.paths`，按 `python -m tools.<分类>.<工具名>` 运行。
- 发布前查 `assets/asset-manifest.json`，按[构建流程](CONTRIBUTING.md)用 `tools/build/build_assistant.ps1 -StageOnly` 生成候选包，核对资源、源码与文件哈希及 `verify`、`verify-output`。切换正式版时先正常退出旧助手，再用 `-Promote` 指向同一候选目录。活动覆盖按[独立策略说明](worker/README.md#独立更新-c-活动策略)核对 Worker 构建、覆盖范围和实际加载版本。

## 目录职责与公开边界

遵循[目录规范](docs/DIRECTORY_LAYOUT.md)。目录整理限于文件布局，移动前查引用，完成后核对入口、链接、资源与发布包。根目录 README 保留使用、构建、验证与目录入口，历史实验放 `docs/`。

| 产物 | 位置与约束 |
| --- | --- |
| C# 回放与模拟设备 | `tests/Ninja3Worker.Tests/Replays/`、`Devices/`。可公开的合成输入随测试维护。 |
| 固定输入 | `tests/fixtures/`，从 `data/` 归档时保留相对目录。历史捕获与[共享回放](tests/README.md#s-级悬赏的三帧回放)按原路径准备。 |
| 本轮采集 | `data/runtime/` 按活动和运行时间分目录，`data/evidence/YYYY-MM-DD/` 保留复现与验证结论，`data/experiments/` 按主题和日期分组。大录像和逐帧记录存 `D:/CodexArtifacts/`，项目保留索引。 |
| 生成文件 | 编译缓存、打包中间文件与构建日志归 `build/`。根目录不堆截图、日志、临时 JSON 或带日期的发布包。`data/` 不放打包缓存或固定依赖，清理前先归档仍需保留的证据。 |

只提交可分发资源。游戏派生模板、训练权重、账号画面、录像、`.n3case`、模拟器配置、个人路径、运行记录和发布二进制留在本地。保留实测原件和模型来源。
