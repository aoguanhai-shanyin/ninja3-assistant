# Python 工具与回放库约定

本文件适用于 `src/` 及其子目录，补充根目录 `AGENTS.md`。模块职责中的 `ninja3_assistant/` 指 `src/ninja3_assistant/`。

正式任务的调度、识别、游戏输入和 WinUI 协议由 `worker/` 下的 C# Worker 执行。此处保留 Python 命令行转发入口、供数据工具及历史回放使用的算法，以及独立诊断所需的设备与试炼模块。

## 模块职责

- `ninja3_assistant/entrypoints/published.py` 将参数转给已发布的 C# Worker，沿用调用方的标准输入输出并返回 Worker 的退出码。
- `ninja3_assistant/scheduling/`：任务各自实现 `run`；Plan 管任务、进度、重试及优先级；Scheduler 按优先级串行调度，不判断具体玩法。
- `ninja3_assistant/runtime/`：任务运行控制和共用实时战斗内核；自动战斗与活动复用同一套帧时效、动作计划和撤回机制。
- `ninja3_assistant/device/`：MuMu 采集和 C++ 输入协议适配；实际触控执行在 `native_touch/`，不在 Python 中新增竞争的输入循环。
- `ninja3_assistant/vision/`：通用场景识别和邀请处理；活动专用识别放在对应活动目录。
- `ninja3_assistant/activities/`：悬赏、情报模拟战和周末活动的流程与策略。
- `ninja3_assistant/combat/`：通用战斗及 Boss 策略；可复用能力放回共用内核，不为每个活动复制一份。

## 修改边界

- 使用 `ninja3_assistant.*` 绝对包导入。兼容命令 `python -m ninja3_assistant` 和 `ninja3-worker` 共用 `published.main` 入口。
- Python 工具统一通过 `ninja3_assistant.paths` 解析项目、资源和已发布 Worker 的位置。
- 导入模块不得启动游戏、进程或输入。采集工具、标注、训练和回放脚本放 `tools/`；测试放 `tests/` 对应领域。
- 高频路径避免重复加载模型、启动子进程、无界排队和大对象分配。性能优化分别测量采集、识别、排队与执行延迟；不未经测量就全局关闭 GC。
- 连续移动计划最多 3 秒，点击计划遵循现有更短的协议窗口；不能把移动期限直接套到点击。新帧可替换或撤回旧计划，过期动作不得补发。
- 暂停、停止、异常和场景退出必须取消剩余输入并释放手指。任务异常保留未完成状态，交由 Plan 重试，不冒充完成或中断全部任务。
- 识别状态、流程决策与设备执行保持职责分离；不得为了通过测试跳过识别边界、输入截止时间或停止屏障。
- 日常依据进度、领取状态和完整滚动扫描判断；不绑定固定任务类型。周末活动轮换时须确认玩法后再进入。
- 修改转发入口时保留 C# Worker 的参数和标准流协议，并用 `tests/entrypoints/test_published.py` 验证。

## 视觉识别与抗干扰

- 先明确决定动作的目标元素及必要上下文，优先识别目标本体、轮廓、边框、图标或关键文字。屏蔽无关背景、动态数值、光影与动画；不能因为整块背景像素差异大，就否定已经匹配的目标控件。
- 识别应兼容明暗背景、透明度、控件按下态、发光及局部遮挡。优先使用对齐的局部特征和正向变体，不靠盲目降低全局阈值或堆叠额外确认来弥补；未识别不能直接当作空位或障碍。
- 有效目标与必要上下文满足后及时触发动作，不等待无关元素或整页完整匹配。例如悬赏Boss头像出现即可释放忍术，血条作为补充信号，不以移动按钮同时可见或血条填充完成为前提。免费标签、货币种类等决定费用的证据仍须确认。
- 短暂遮挡或单帧漏识别不应立即打断已有的有界动作计划；只在限定窗口保留，不盲目续发。确认绳索、邀请、结算或场景退出，以及暂停、停止时，按玩法要求立即取消相关输入，不能恢复旧帧或过期动作。
- 用真实连续帧覆盖正常、按下、遮挡、亮暗和无关页面的正负回归，分别检查漏识别、误识别及延迟。区分目标首次可见、算法识别、指令执行与游戏实际效果，不用匹配分数或输入日志代替实测结论。

## 验证

在项目根目录使用 Python 3.12 环境，先执行 `python -m pip install -e .`。

- 无游戏素材的核心回归：`python -m tools.testing.run_portable_tests`。
- 按改动领域运行对应测试，例如：`python -m unittest tests.scheduling.test_task_planner tests.runtime.test_realtime_battle -q`。
- C++ 输入协议改动：先执行 `cmd /c native_touch\build.cmd`，再执行 `python -m unittest tests.device.test_native_touch_protocol tests.device.test_native_plans -q`；使用 mock，不连接正式游戏。
- 本地素材齐备时全量验证：`python -m unittest discover -s tests -t . -q`。
- 正式入口或资源路径变更后，检查转发命令能启动 `dist/Ninja3Assistant/worker/Ninja3Worker.exe --help`。完整构建使用 `tools/build/build_assistant.ps1 -Python <python.exe>`。

测试通过只能证明检查范围内的行为。移动、绳索及避障改动按根目录约定先在训练所验证连续画面，不把协议日志当作稳定上分证据。不提交私有素材、模型、截图和运行数据。
