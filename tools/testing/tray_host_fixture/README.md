# 托盘宿主的隔离验证

只能使用发布包的**独立临时副本**。在副本里，用编译出的 `TrayFixture.exe` 替换 `worker/Ninja3Worker.exe`，并在副本根目录保留另一个名为 `TrayFixture.exe` 的同一文件。不要覆盖正式发布包。

1. 运行副本里的 `Ninja3AssistantHost.exe`。运行副本的 `TrayFixture.exe start`，记下它返回的模拟 Worker PID。该程序输出合成事件和模拟 SDK 诊断，不会连接游戏。
2. 运行 `TrayFixture.exe multiple`。第二个模拟实例进入战斗，第一个的普通采集预算降到 20 FPS，第二个保留 60 FPS。暂停、继续、退出第二个实例时，第一个的预算依次为 60、20、60 FPS。看到 `multi-instance-ok` 后最小化副本窗口并验证其 WinUI 进程退出。运行 `TrayFixture.exe pause-resume`，应返回相同的 Worker PID、校验过期 PID 命令被拒绝，并验证暂停与继续状态。
3. 保持窗口关闭，运行 `TrayFixture.exe stop`。它验证结算计数、最终指标及退出状态，并检查助手日志是否保留进度、恢复通知和任务异常，排除标准错误流里的坐标、普通文本和模拟 JSON 事件。点击副本的托盘图标或再次运行副本的宿主，确认创建新窗口，原宿主 PID 不变。
4. 通过托盘退出。可用副本的 `TrayFixture.exe exit` 清理只剩托盘的隔离实例。
