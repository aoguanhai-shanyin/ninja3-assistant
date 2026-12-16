# Agent 开发、调试与验收

在任务里写明**模块、复现条件、预期行为和验证范围**。例如「只调 `bounty_s`。悬赏状态读取出错后，其他日常应先完成，悬赏应保留进度并重试。用离线模拟验证」。活动 ID、共用源码、回放命令和实机开关见[活动调试索引](docs/ACTIVITY_DEBUGGING.md)。帧循环、OCR、托盘等公共模块见下面的定向检查。

## 1. 定位改动和准备环境

从仓库根目录运行 `git status --short`。先读[项目约定](AGENTS.md)，保留工作区中已有的改动。正式任务逻辑位于 C# Worker。修改历史 Python 回放时可查 [Python 子目录约定](src/AGENTS.md)，修改界面时可查 [WinUI 子目录约定](winui/AGENTS.md)。

Windows 开发环境使用 Python 3.12、.NET 11 SDK、Windows SDK 和带 x64 工具链的 Visual C++ Build Tools。首次建立环境时运行以下命令，已有虚拟环境可直接激活。

```powershell
py -3.12 -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -r requirements-lint.txt -e .
```

以下命令用 `$sdk` 指向 .NET SDK。在同一 PowerShell 中设置一次，确认版本为 11.x。准备完整发布包时，另外运行 `python -m pip install -r requirements-dev.txt -e .`，并按[资源说明](assets/README.md)准备本地模板和模型。

```powershell
$sdk = if (Test-Path .\build\dotnet11\dotnet.exe) { (Resolve-Path .\build\dotnet11\dotnet.exe).Path } else { 'dotnet' }
& $sdk --version
```

## 2. 复现、修改、按模块回归

先用旧实现重现问题，记下输入、命令和失败的断言。修复后对同一输入复跑。对时序问题保留连续帧，至少覆盖触发动作和应撤回动作的条件。多个活动 ID 共用源码时，按受影响的调用路径补回归。[运行架构](docs/ARCHITECTURE.md)

改了 Worker 源码后，先生成包含本次改动的开发 Worker。下面的输出位于 `build/`。需要识别素材时，给回放传 `--assets $assets`。示例使用已有正式包的资源目录，其中包含打包时生成的 S 级悬赏批量模型和周末匹配器。如果本次改了资源，使用第 4 步候选包的 `worker/assets/`。历史截图另从 `tests/fixtures/` 读取。

```powershell
& $sdk publish worker/Ninja3Worker.csproj -c Release -o build/agent-worker
& $sdk publish tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release -o build/worker-tests
$worker = (Resolve-Path .\build\agent-worker\Ninja3Worker.exe).Path
$runner = (Resolve-Path .\build\worker-tests\Ninja3Worker.Tests.exe).Path
$assets = '.\dist\Ninja3Assistant\worker\assets'
& $worker --mode activity-abi
```

`Ninja3Assistant.slnx` 是 IDE 中打开 C# 工程的入口，按 Applications、Tests 和 Tools 分组。Worker 源码按[职责放到项目内的子目录](docs/DIRECTORY_LAYOUT.md)，工程文件与发布入口不变。`global.json` 约束 SDK 到 .NET 11，`Directory.Build.props` 与 `.editorconfig` 分别统一 MSBuild 默认值和 C# 规则。

运行 `& $sdk test tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release` 执行 xUnit 用例。下表中的回放入口会先比对测试程序和所选 Worker 的 `Ninja3Worker.dll` SHA-256。

| 要调的模块 | 首先运行 | 观察结果 |
| --- | --- | --- |
| 单个活动，如 `bounty_s` 或 `boss-profile` | 在[活动索引](docs/ACTIVITY_DEBUGGING.md)找到该 ID，选择专用回放。构建该活动可用 `python -m tools.build.build_activity bounty_s --worker $worker --dotnet $sdk --output-dir build/agent-activities` | 构建检查 DLL 与指定 Worker 的绑定。索引另列行为回放及其执行的策略版本。 |
| 日常调度、帧循环、触控时序 | `python -m tools.testing.worker_replay --worker $worker --runner $runner --mode verify` | 检查失败重试、过期动作、负载下的最新帧、暂停及释放触点。 |
| JSON 行输出、慢消费者 | `python -m tools.testing.worker_replay --worker $worker --runner $runner --mode verify-output` | 回放输出拥塞，核对控制和结束事件。 |
| MuMu SDK 连接与原生输入 | `python -m tools.testing.verify_sdk_session --worker $worker --runner $runner` | 模拟 SDK 检查连接复用、启动时取消和调用错误。独立 C++ 协议回归见[测试说明](tests/README.md)。 |
| OCR 识别、空闲释放 | `python -m tools.testing.worker_replay --worker $worker --runner $runner --mode verify-ocr --repository . --assets $assets`，空闲释放用 `verify-ocr-idle` | 核对回执的 `verified`。缺少 OCR 案例清单时，`verify-ocr` 会返回 `skipped=true`，退出码仍可为 0。 |
| Python 控制接口 | `python -m unittest tests.tools.test_assistant_control -q` | 检查参数、状态和控制命令。其他 Python 改动按测试包、类或单个方法指定。 |
| WinUI 与托盘宿主 | 按 [WinUI 约定](winui/AGENTS.md)编译，启停及窗口重连用[托盘隔离验证](tools/testing/tray_host_fixture/README.md) | 在发布包的独立副本中用模拟 Worker 检查暂停、恢复和退出。布局改动另查实际窗口。 |

若修改的是供当前正式版加载的外置策略，构建时将 `--worker` 指向 `dist/Ninja3Assistant/worker/Ninja3Worker.exe`。插件绑定宿主程序集的 MVID，开发 Worker 和正式 Worker 可能不同。调试阶段用单独的 `--output-dir`。`--install` 会更新当前用户下同一 Worker 构建的实例可见的 DLL。活动创建、版本切换和回退规则见 [Worker 说明](worker/README.md#独立更新-c-活动策略)。

## 3. 提交前验证

代码改动使用与 CI 相同的检查。C# lint 在 Windows 上构建整个 x64 Release 解决方案，编译和分析器警告视为错误。现有 WinUI 文件夹选择器的 WUI1001 只在对应源文件降为建议，未改动界面行为；暂不将全量自动格式化作为门控。Windows verify 另外构建 Worker 并运行测试和离线回放，插件输出在 `build/core-activities/<Worker MVID>/`。只改文档时，检查相对链接、示例参数，并实际运行所改的离线示例即可。

```powershell
python -m ruff check src tests tools
python -m tools.testing.lint_csharp --dotnet $sdk
python -m tools.build.check_assets --tracked-only
python -m tools.testing.verify --dotnet $sdk
```

只跑无私有素材的 Python 核心用 `python -m tools.testing.run_portable_tests`。本地证据齐全时用 `python -m unittest discover -s tests -t . -q` 扩大回归。若有失败，记录具体用例、缺失输入及与改动前的差异。启用仓库提交钩子前先核对现有 `core.hooksPath`。[测试范围](tests/README.md) · [钩子约定](AGENTS.md#开发与提交检查)

## 4. 候选包、实机调试与发布

需要验证交付物时，构建候选包，先核对它的清单和 Worker。以下命令在同一 PowerShell 中运行，`$candidate` 取构建脚本输出的实际目录。

```powershell
$python = (Resolve-Path .\.venv\Scripts\python.exe).Path
& $python -m tools.build.check_assets
if ($LASTEXITCODE) { throw '缺少发布资源' }
$candidate = & .\tools\build\build_assistant.ps1 -StageOnly -Python $python -DotNet $sdk | Select-Object -Last 1
& $python -m tools.build.frame_release_manifest $candidate --check
```

在用户指定的实例和任务范围内做实测。先核对实例、现有 Worker 和所测包路径。需要先看当前游戏画面时，可以用候选包单次执行 `probe`，通过 MuMu SDK 采集并返回场景，无触控。要求游戏已在所选实例打开，窗口为 1280×720 横屏。

```powershell
$candidateWorker = Join-Path $candidate 'worker/Ninja3Worker.exe'
& $candidateWorker --mode probe --folder '<MuMu安装目录>' --index 1
```

需要实际操作时，按[单活动控制示例](AGENTS.md#游戏实测)用本机服务启动，`--worker` 传此次候选包，`--index` 传实际编号。只传所测活动的开关。用 `status` 核对状态，用 `screenshot` 留下关键帧，验证 `pause`、`resume` 后用 `stop`、`exit` 收尾。移动策略先在训练所核对连续画面。记录采集、识别、实际触控和游戏结果，本轮证据归入 `data/evidence/YYYY-MM-DD/`。固定回放从 `tests/fixtures/` 读取。协作者可按[悬赏回放说明](tests/README.md#s-级悬赏的三帧回放)恢复已授权共享的三张固定帧。账号信息和个人路径仅留本地。

交付时说明所测模块、Worker 路径或版本、复现输入、通过的断言和仍缺的证据。用户要求切换正式版时，正常退出旧助手及其 Worker，在同一终端发布已验收的候选包，再从正式位置复核。

```powershell
& .\tools\build\build_assistant.ps1 -Promote $candidate -Python $python -DotNet $sdk
& $python -m tools.build.frame_release_manifest .\dist\Ninja3Assistant --check
& .\dist\Ninja3Assistant\worker\Ninja3Worker.exe --mode activity-abi
```
