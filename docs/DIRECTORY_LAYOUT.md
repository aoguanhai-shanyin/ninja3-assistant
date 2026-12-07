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

worker/
  Ninja3Worker.csproj    .NET 11 Worker 工程
  Program.cs            Worker 入口和任务装配
  Activities/           活动注册、插件契约及各玩法的策略和专用识别
    Abyss/              深渊备战与家族深渊
    BossProfile/        可配置 Boss 躲避
    Bounty/             普通、S 级、应邀及逆袭悬赏
    Daily/              签到、商店、邮件和其他日常
    Family/             家族首领及家族战
    Hayabusa/           隼白战斗、板型和视觉模型
    Intelligence/       情报模拟战
    Regional/           地区首领
    Weekend/            周末轮换、竞速及鬼族玩法
    Workshop/           创意工坊
    Xumi/               须弥幻境
  Combat/               跨玩法的战斗和避障组件
  Device/               MuMu SDK 连接、采集和触控设备
  Diagnostics/          训练探针、模拟帧与截图
  Navigation/           共用页面、菜单、组队等待及弹窗
  Protocol/             JSON 行控制、输出及序列化
  Runtime/              帧循环、触控调度及计时
  Scheduling/           日常任务选择、重试与持久进度
  Vision/               共用 OCR 和 WinML 会话
tests/Ninja3Worker.Tests/ C# xUnit 用例与测试程序入口
  Replays/               活动、协议、帧循环的离线回放与固定输入定义
  Devices/               模拟帧源、触控设备和 SDK 会话验证
winui/                   Windows 界面
native_touch/            独立 C++ NinjaTouch 诊断程序及协议
```

Worker 按职责放置源码。活动专用识别和流程放在同一玩法目录，共用组件单独归类。目录与编译后的类型名独立，现有活动 DLL 仍按宿主完整类型名和 MVID 绑定。

`tests/` 下的 Python 测试按 `activities/`、`combat/`、`device/`、`runtime/`、`scheduling/`、`vision/`、`entrypoints/` 和 `tools/` 对应分组。本地固定回放证据放在 `tests/fixtures/`，保留原有相对目录结构。例如原 `data/evidence/<日期>/<活动>/` 改为 `tests/fixtures/evidence/<日期>/<活动>/`。该目录由 Git 忽略，不随源码发布。

正式 Worker 位于 `dist/Ninja3Assistant/worker/Ninja3Worker.exe`，由 C# 直接调用 MuMu SDK 执行实时输入，同目录的 `assets/` 存放识别资源。发布根目录下的 `NinjaTouch.exe` 用于独立诊断与协议工具。

在项目根目录执行 `pip install -e .` 后，可用 `python -m ninja3_assistant` 或 `ninja3-worker` 将参数转给已发布的 Worker。Python 工具使用 `python -m tools.<分类>.<工具名>` 启动，通过 `ninja3_assistant.paths` 定位资源。

`assets/` 存放代码依赖的固定资源。自研且可分发的文件随 Git 管理，游戏派生素材和训练权重仍按资源清单在本地准备。`configs/` 只跟踪公开说明和示例。

`build/`、`dist/`、`data/` 分别存放构建缓存、完整发布包和本地运行、实验输出，均由 Git 忽略。正式运行、打包与固定回放输入不依赖 `data/`。清理前应归档需要长期复用的截图、日志及实验结果。
