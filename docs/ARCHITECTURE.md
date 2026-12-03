# 架构

当前发布包含 Native AOT 的 WinUI 和托盘宿主，以及自带 .NET 11 运行时的 Worker。默认入口由托盘宿主持有 Worker 的 JSON 行控制管道，WinUI 恢复后可以重新连接。Worker 将 MuMu SDK 最新帧交给游戏页面识别，策略按帧生成有截止时间的输入计划，C# 触控线程直接调用 MuMu SDK，复用采集连接和 SDK 锁。暂停、切换场景和停止都撤回上一代动作。独立 C++ NinjaTouch 保留给诊断工具和协议回归。页面 API、时序验证和实机回放入口见 [Worker 说明](../worker/README.md)。

C# xUnit 用例和离线活动回放位于 [Ninja3Worker.Tests](../tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj)。该工程直接引用 Worker，向策略提供模拟画面和触控设备。测试程序单独发布到 `build/worker-tests/`。运行命令和素材范围见[测试说明](../tests/README.md)。

活动构造工厂在 [Activities.cs](../worker/Activities.cs) 注册。每个活动的可选本地 DLL 使用独立的可回收加载上下文，共享宿主中的页面、帧、输入和进度类型。加载仅发生在创建任务的边界，当前任务和挂起的任务都保留原实例。构建与校验命令见 [Worker 说明](../worker/README.md#独立更新-c-活动策略)。

`DailySequence` 选择下一项可执行任务，各任务根据新画面判断进度和结果。策略通过 `screen.Find(GameControl.OpenDuelArena)` 查询决斗场入口，通过 `screen.Tap(GameControl.OpenHouse, touch)` 进入小屋。编队、选牌等业务状态由各活动的页面模型读取。日常共用入口的场景条件和位置见 [GameScreen.Navigation.cs](../worker/GameScreen.Navigation.cs)。

地区首领使用同一帧循环，排在所有其他已启用任务之后；其他任务等待重试时也不会提前开始。地区聊天由 `RegionalWatch` 按金色轮廓定位，再用 MuMu 原始帧裁出的整块加入按钮和首领关卡标题图片确认同一卡片。不使用 OCR，不按 Boss 头像筛选。按逆袭 S 的抢队间隔优先点击最新的可加入招募，满员时继续尝试，新卡出现时在下一个可点击帧切换。识别到「加入多人战房间失败」、解散、关闭或已经开战的画面提示后，撤销余下的点击并跳过该条招募。聊天消失后立即恢复房间、配队和战斗识别。配队复用悬赏方案，战斗复用忍币带移动、忍术和武器控制；有新任务可执行时，在安全页面退出并让出，战斗先结算。成功结算立即按模拟器实例保存并去重，每个任务日最多10次，失败或中断不计，沿用北京时间05:00日界。

正式任务按实例设置三个采集目标。默认工作 1 Hz、地区频道挂机监听 20 Hz、战斗 60 Hz。Worker 根据活动状态切换目标，看到可加入招募的首个采集帧就尝试点击。尝试抢队和检查反馈期间保留原有 60 Hz，入房反馈只处理提示所在的小区域，连续帧区域像素和检查范围都相同时复用识别结果，不改变点击间隔。

`python -m ninja3_assistant` 和 `ninja3-worker` 都将参数、标准输入输出和退出码转交给发布包的 C# Worker。控制工具的任务和截图也使用该 Worker。Python 代码继续用于离线回放、模型准备、训练所试验和显式页面诊断。

文字识别由 C# `OnnxOcr` 执行 PP-OCRv6 small 的检测、透视裁剪、批量识别和 CTC 解码。模型经 `WinMlSession` 显式使用 CPU，避免此前小图在 TensorRT RTX 上的数值异常。`OcrQueue` 在帧循环开始前加载和预热模型，保留容量为 1 的最新请求队列；结果仍须通过代次、新帧和任务页面条件确认。字符位置由 CTC 时间步映射回原图，供日期、费用和按钮定位使用。模型及字典随发布包放在 `worker/assets/ocr/ppocrv6-small/`，不需要 Python OCR 进程或系统 OCR 语言包。

## 历史 Python 实现与回放工具

旧版曾由 WinUI 启动 Python Worker。历史实现中的 Plan 管理任务、进度、重试和优先级，Scheduler 按优先级串行调度，各任务各自实现 `run`。以下模块及行为记录供维护素材、对照算法和诊断工具时查阅。

| 模块 | 职责 |
| --- | --- |
| `src/ninja3_assistant/scheduling/activity_task.py` | 活动任务接口与入口 |
| `src/ninja3_assistant/scheduling/task_planner.py` | 日常优先、后续目标、重试与对局恢复 |
| `src/ninja3_assistant/scheduling/task_scheduler.py` | 执行 Plan 提供的任务顺序 |
| `src/ninja3_assistant/game_ui/` | 页面观察、具名操作和菜单导航图 |
| `src/ninja3_assistant/runtime/realtime_battle.py` | 共用实时内核：新鲜帧、识别节奏、动作计划和撤回 |
| `src/ninja3_assistant/device/native_touch.py` | Python 到 C++ 的有界命令协议 |
| `native_touch/main.cpp` | 多手指触控执行、截止时间及释放 |
| `src/ninja3_assistant/vision/template_match.py` | Python 共用的 WinML 模板匹配图，一次推理返回页面、障碍和武器得分 |
| `src/ninja3_assistant/activities/weekend/runner.py` | 周末竞速（多人 / 同屏）页面状态机、正向避障、武器释放、死亡处理与日常领取；识别与输入均走共用内核 |

连续移动可提交最多 3 秒，点击计划使用更短的时间窗口；后续帧可替换或撤销。地面移动、应急跳跃、武器/卡牌按手指分配；暂停、停止和场景退出取消剩余动作。玩法策略不得另开相互竞争的输入循环。

历史 Python 模板匹配器通过 `vision/template_match.py` 的 `CATALOG` 统一登记障碍、页面、武器图标及各周末轮换模板，共用一张 WinML 图 `assets/template-match.onnx`。模板像素以外部初始化器在启动时注入，图只含算子结构。每个模板分支复现 `cv2.matchTemplate(..., TM_CCOEFF_NORMED)`，沿用实测阈值。同一搜索区域的模板共用一个 ROI 输入，一帧只推理一次。

周末多人竞速不再区分轮换版本：竞速由距离板、竞速标记或烟雾遮挡时仍可见的特效标记确认，绳索、木板、冰面与水面统一按地形和障碍处理；武器就绪由技能簇亮度判定，图标亮起才把武器点并入计划。页面识别、障碍定位和武器状态来自同一次推理，动作仍由 `RealtimeBattleKernel` 管理。赛后轨迹「返回」作为独立阻塞状态；打满模式由同一 Worker 内的跨局进度记录已确认结算的场次，按北京时间每日 05:00 的任务日界重置，达到所选场次（4–25）或无限打时手动停止为止，本周轮换没有 25 场上限。死亡按玩法规则处理：多人竞速的「选择忍者接力」弹框只跳过、不接接力；同屏竞速等待自行复活后先跳出危险区。

这些 Python 模块位于 `src/ninja3_assistant/`，使用绝对包导入。`paths.py` 提供源码树、资源和正式 Worker 路径。正式程序的发布脚本位于 `tools/build/`。各领域的工具与测试位置见 [目录规范](DIRECTORY_LAYOUT.md)。

目录迁移不改变任务优先级、触控时序或玩法策略。数据与发布输出隔离，公开仓库不包含游戏派生素材。

### Python 页面诊断与导航

`GameUI.observe()` 返回当前页面 ID、已确认的控件和采集代次。活动根据识别结果选择具名操作，由 `GameUI.perform(observation, name)` 核对新帧、动作时限和运行状态后提交 NinjaTouch。购买、领取、编队和开战的条件与结果确认由各活动管理。高频战斗与抢队继续使用已有的实时输入机制。

`GameUI.plan_route(source, target)` 查询已登记的最短菜单路径。`GameUI.navigate(target)` 每次执行一个安全跳转，观察落点后重新规划，并在观察到目标页面时报告到达。抢队、购买、领奖和保存等需要活动主动选择的控件由活动执行。页面 ID 和跳转登记在 `game_ui/pages.py`。

需要读取业务状态时，可以传页面类型取得同一会话中的页面对象。页面在 `game_ui/` 中定义识别证据、只读字段和操作。活动决定何时执行动作。小屋页也供每日清理使用。

```python
from ninja3_assistant.game_ui.house import HousePage

house = ui.navigate(HousePage)
if house.can_collect_fragments:
    house.collect_fragments()

# 确认弹窗出现后读取当前页。
confirm = ui.read_page(HousePage)
if confirm and confirm.can_continue_training:
    confirm.continue_training()
```

`house.training_remaining` 是该帧确认的剩余秒数。控件匹配优先使用局部画面和前景掩码，动作提交前复核新帧中的目标及相关条件。未确认状态保留为未知。续练确认核对饭团费用和按钮，导航图仅负责进出小屋。

模拟器已经打开游戏时，可以通过 `assistant_control` 的 `page`、`navigate` 显式调用上述 Python 页面诊断。服务只监听本机。在同一实例开始独立导航前先停止正在控制游戏的任务。

```powershell
python -m tools.diagnostics.assistant_control --folder '<MuMu安装目录>' --index 1 --serve
python -m tools.diagnostics.assistant_control --command page
python -m tools.diagnostics.assistant_control --command navigate --page intelligence.tasks
python -m tools.diagnostics.assistant_control --command status
python -m tools.diagnostics.assistant_control --command exit
```

同样的命令可通过 JSON 行或 HTTP `POST /command` 发送。导航命令形如 `{"command":"navigate","page":"intelligence.tasks"}`。`status` 的 `navigation` 字段报告目标、状态、最后观察到的页面和已执行步骤。需要取消时发送 `stop`。

### 历史每日清理策略

`DailyTask` 的每个清理项目独立运行，共用 `activities/daily/vision.py` 的页面识别、`flow.py` 的无输入决策和 `runner.py` 的 SDK 取图及 C++ 执行。Plan 将清理放在活动日常之前，小屋到时后在安全检查点优先执行。当前限时签到支持十日签到和三千日答谢礼，活动轮换后需更新识别与入口，未确认状态保留未完成。

免费操作在提交前用新截图重查按钮中的免费标签，每次运行最多发送一次免费请求；结果页只点左侧确定。商店按忍币图标筛选，购买弹窗再确认货币；悬赏奖册买后会从列表移除，按商品图像识别当前位置。未知画面、库存或货币不计作完成。主动邀请开关控制自建悬赏队伍的好友和族员招募。自动接受开关控制所选等级的好友、族员邀请及跨任务安全交接。两项独立传给 Worker。截图、决策和原生输入事件保存在本地 `data/runtime/daily-cleanup/runs/`。

主页通过集会所与召唤锚点识别，按实际文字及图标定位可移动入口。首次说明页、邀请和奖励优先于背景页面。同一页面与等待原因持续 12 秒无进展时，限时签到入口缺失，以及已识别的试炼、竞技场和答题页面无法确认关键状态时返回 `DEFERRED_TODAY`，其他等待返回 `WAITING`。Plan 在内存中保留暂缓项目的未完成状态，运行跨过北京时间 05:00 时重新启用。等待期间每 5 秒保留证据。整帧与局部 OCR 结束后检查停止及暂停代次，恢复后重新取帧。

`resources.py` 按模拟器实例保存小屋结束时间。续练需5饭团，扫荡前预留 `max(0, 5 - floor(距结束秒数 / 1800))`，倒计时未知时预留5点。Plan 启动时读取倒计时，到期后把小屋排在其他可切换任务之前。对局先恢复到安全检查点，小屋异常冷却后恢复最高优先级。

通灵兽喂养根据已选奖励确认巡逻路线。竞技场奖励与老板娘答题各自有独立任务。答题在 `data/runtime/daily-cleanup/landlady-quiz.sqlite3` 保存游戏明确反馈的选项正误，以题干和选项文字匹配乱序答案。运行 `python -m tools.datasets.import_landlady_quiz '题库.csv'` 可更新本地基准表。CSV 使用 UTF-8 编码，表头为 `题目,答案`。游戏确认的正确答案优先，基准答案需匹配可见选项并通过错误记录筛选。读不到已知答案时在剩余选项中随机选择，随后继续记录游戏反馈。

`activities/bounty/daily_flow.py`、`daily_vision.py` 和 `daily_runner.py` 分别负责每日悬赏的菜单决策、页面识别和执行。普通悬赏按D/C/B/A单一等级清理3次及1次明确免费的购买次数；S召令作为独立日常清理当前最多7次累计奖励，未解锁和无召令状态不冒充完成。等级滑块仅传递所选普通等级，游戏逻辑不在WinUI中重复实现。

悬赏战斗通过 `combat.py` 复用 `RealtimeBattleKernel` 和C++多指计划：地面以两个控制按钮的白色轮廓识别并续接滑步，排除动态背景明暗；绳索撤回移动。Boss头像外框与Lv前缀出现、忍术控件可见时立即提交忍术，血条作为补充信号，不等待血条填充或移动按钮同时可见。忍术与左右武器使用独立手指，不等待能量达到100%。菜单才运行OCR；战斗中的未知过渡最多0.5秒保留已提交的有界计划，不续发或阻塞于OCR，超时再取消。确认邀请、结算、场景退出以及暂停、停止时及时取消输入。无可加入队伍时以等待状态交回Plan稍后重试，继续其他日常；结算后读取真实剩余次数。

### 历史情报模拟战选牌策略

`activities/intelligence/policy.py` 使用卡库费用、基础攻击、属性、职业及已支持的效果，在当前金币和空位限制内搜索多张商店卡的购买顺序与站位。每个可支付的商店子集保留 3 个站位候选，避免低攻击的特殊胜利组件被普通伤害方案全部挤掉。比较到第 5 回合的估算伤害、上场伤害、两回合增益及剩余金币伤害；相邻加成按上下左右计算。支持五虎、武器、火系、水系同行、雷系门槛及行列联动。每个商店位置最多购买一次；每次执行一步，新截图中的棋盘、商店和金币与预期一致时续接原组合的位置，状态变化时废弃余下方案并重新规划。暂停、换回合、刷新和对局结束清空组合。续接日志单独标记原组合估值，不将其当成剩余方案的新估值。

经济牌计入黑卡固定收入和御守的属性种类收入。后续收入不能支付当前回合购牌，末回合结束的收入没有购牌收益。未来金币按当前商店的中位攻击/费用估算再投资价值（换算限制在 0.5–2），受空位乘商店中位费用的容量限制。空位少于后续购牌轮次时，额外估算保留现有金币的机会价值，避免只比较眼前正伤害便填满最后空位；末回合不再计这项未来收益。未来投资金额从现有金币与已知后续收入的同一预算中扣除，剩余金额才计老板娘伤害，再与全存币方案取较高者，避免一份金币双算。没有假定未来商店的具体牌或固定基础补助。日志记录保留金币、空位、持币机会估值和空位稀缺度；这些都是启发式估算。轮回戒的两次刷新仅在回合结束后产生，每次按 `0.5 × 攻击/金币换算 × 后续回合数` 估值，并限制在可用空位内。执行刷新依据实际可见计数，计数下降后才允许继续使用额外刷新。

鬼斩特殊胜利要求触发角色与三种不同 ID 的鬼斩铠甲同时在场；重复铠甲和只有铠甲没有触发角色均不算。可见且付得起的获胜组合优先于普通伤害；已经满足时不再购牌或刷新，保留阵容准备。

这是有界估算，不保证全局最优。已有临时增益和历史上场次数仍未追踪。日志中的 `estimated_gain` 是综合收益估值，不是胜率。`selection` 记录预算、花费、剩余金币、组合、站位、联动增益、每回合收入、后续收入、经济增益、回合结束产生的刷新、特殊胜利条件及估算参数；界面状态同步显示中文选择理由。

未知棋盘卡保留占位，未知商店卡不猜测身份；已识别的卡仍可购入。没有已知可购买卡时短暂重读一次，仍无法识别则使用可用的本回合刷新，或结束购牌，避免无限等待。

空卡背增加灰度图案与边缘轮廓的联合匹配，不能仅凭没有认出卡牌就判空。深色卡背及绿色加号卡背的新增变体要求灰度与对比度归一化后的轮廓在同一位置对齐，独立的小号加号模板用于确认可放位置。头像被攻击/伤害提示遮住时，使用卡名、候选间隔和至少两块空间对齐的头像局部共同确认。只有卡名、只有头像或裁剪严重错位时继续保留未知。真实未知样本的人工复核及图像留在本地证据目录，回归同时检查真卡、空卡背、空白、噪声和姓名/头像冲突。

每次运行目录的 `unknown-cards/` 保存未知卡整帧、裁剪和 `index.jsonl`，同时向 `events.jsonl` 写入 `unknown_cards` 事件，包含位置、轮次、选中状态及前三个画面匹配候选。候选分数不等于识别确认。按缩略图去重，每个位置/轮次最多保存 3 个变体，每次运行最多 128 个裁剪。这些文件留在本地，不进入公开仓库。
