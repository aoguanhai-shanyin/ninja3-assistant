# 目录规范

正式 WinUI 和 Worker 的 C# 源码位于 `winui/` 和 `worker/`。Python 工具及历史回放库采用 `src` 包布局。根目录只放项目元数据、使用说明和启动脚本，不放业务模块或打包配置。

```text
src/ninja3_assistant/
  entrypoints/           published.py 将 Python 命令行调用转发给发布包的 C# Worker
  scheduling/            任务接口、Plan、Scheduler、导航与结果
  game_ui/               游戏页面模型、操作执行、菜单导航图
  runtime/               运行控制、实时战斗内核、输入调度
  device/                MuMu SDK、原生触控、宏与设备能力
  vision/                统一 WinML 模板匹配、通用场景、邀请与 GPU 分割
  activities/
    bounty/              悬赏流程
    intelligence/        情报模拟战
    weekend/             周末竞速（多人 / 同屏）与正向避障（识别走 vision/template_match）
  combat/
    boss/                通用 Boss 策略与诊断
    hayabusa/            隼白识别、策略与录像调试
  paths.py               Python 工具的资源路径、项目根目录与正式 Worker 路径

tools/
  build/                 统一构建、资源预检
  capture/               画面与输入采集
  replay/                离线回放与渲染
  benchmarks/            时序及性能分析
  datasets/              标注、图册与数据集准备
  models/                模型生成、训练与评估
  diagnostics/           控制端、网络与显式实测
  testing/               核心验证与本地素材回放入口

worker/                  .NET 11 Worker、游戏页面、任务、视觉与触控调度
winui/                   Windows 界面
native_touch/            独立 C++ NinjaTouch 诊断程序及协议
```

`tests/` 按 `activities/`、`combat/`、`device/`、`runtime/`、`scheduling/`、`vision/`、`entrypoints/` 和 `tools/` 对应分组。统一历史图像仍保留在本地 `tests/fixtures/`，不随源码发布。

正式 Worker 位于 `dist/Ninja3Assistant/worker/Ninja3Worker.exe`，由 C# 直接调用 MuMu SDK 执行实时输入，同目录的 `assets/` 存放识别资源。发布根目录下的 `NinjaTouch.exe` 用于独立诊断与协议工具。

在项目根目录执行 `pip install -e .` 后，可用 `python -m ninja3_assistant` 或 `ninja3-worker` 将参数转给已发布的 Worker。Python 工具使用 `python -m tools.<分类>.<工具名>` 启动，通过 `ninja3_assistant.paths` 定位资源。

`assets/`、`configs/` 的公开清单与示例保留在根目录。游戏派生素材、模型和实际配置只在本地。`build/`、`dist/`、`data/` 继续分别存放构建缓存、完整发布包和运行/实验记录，并由 Git 忽略。本次整理不搬动历史素材或录像，不改其模型来源。
