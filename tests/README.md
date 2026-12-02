# 验证范围

在项目根目录运行便携 Python 测试。

```powershell
python -m tools.testing.run_portable_tests
```

这些测试覆盖任务规划、活动状态机、实时帧与动作计划、取消、预算组合选牌、未知卡证据归档、策略及模拟输入，无需游戏素材和模拟器。

Windows 提交验证使用 `python -m tools.testing.verify`。它编译 NinjaTouch，将 Worker 发布到 `build/core-worker/`，检查帧循环、慢输出、家族深渊调度和模拟 SDK 会话，再运行便携 Python 测试和原生输入协议模拟测试。插件检查覆盖替换、拒绝与卸载，并针对这个 Worker 编译、绑定全部活动 DLL，输出到 `build/core-activities/`。按模块验证策略行为时，从[活动调试索引](../docs/ACTIVITY_DEBUGGING.md)选择对应的回放。

GitHub Actions 还运行 `python -m ruff check src tests tools` 和 `python -m tools.build.check_assets --tracked-only`。从准备开发环境到打包验收的步骤见[开发指南](../CONTRIBUTING.md)。

`python -m unittest discover -s tests -t . -q` 是本地完整回归入口。历史回放所需的截图和记录放在 `tests/fixtures/`，从旧 `data/` 恢复时保留其下的相对路径（例如 `data/evidence/...` 改为 `tests/fixtures/evidence/...`）。这些本地证据以及游戏识别模型不随公开仓库分发，也不依赖当前 `data/`。缺少证据时，不能把完整回归失败当成核心逻辑回归，也不能宣称完整套件已通过。

训练所过渡测试按固定 45 秒期限检查；原生延迟指令按各自执行窗口、循环计数按明确周期边界检查，避免混入下一周期。避障、绳索登板与稳定上分仍需实机验证。

## S 级悬赏的三帧回放

`bounty_s_115602` 使用 2026-11-19 11:56 录制的悬赏大厅、任务列表和订单界面。三张 PNG 保存在私有素材库，公开源码保存[逐帧 SHA-256 和四次预期点击](../tools/testing/fixtures/bounty_s_115602.json)。参与公开核心测试只需检出源码。需要重放这一批画面的协作者，请用已获私有库读取权限的 GitHub 账号登录 `gh`。[固定版本下载](https://github.com/aoguanhai-shanyin/ninja3-assistant-fixtures/releases/tag/bounty-s-115602-v1)

在新检出的项目根目录运行以下 PowerShell。ZIP 解压后，固定输入位于 `tests/fixtures/runtime/daily-cleanup/runs/20261119-115602-176300-bounty-S/`。已有这三张图时可直接运行回放。

```powershell
$tag = 'bounty-s-115602-v1'
$pack = "build/fixture-packs/$tag.zip"
gh release download $tag --repo aoguanhai-shanyin/ninja3-assistant-fixtures --pattern "$tag.zip" --dir build/fixture-packs
if ($LASTEXITCODE) { throw '下载失败，请检查私有素材库读取权限' }
if ((Get-FileHash -LiteralPath $pack -Algorithm SHA256).Hash -ne '9B97D08BA6F0AEA96D45FF53185C9C40645CE564017EBD672DF79DCE1E8D3A3E') { throw '素材包 SHA-256 不符' }
Expand-Archive -LiteralPath $pack -DestinationPath .
```

先运行上文的 Windows 验证生成当前源码对应的 Worker，并准备[识别资源](../assets/README.md)。示例从现有发布包读取资源，其中需包含 S 级悬赏模型、模板和 OCR 资源。本例使用 Windows ML GPU，通过模拟触控执行。

```powershell
python -m tools.testing.verify_daily_worker --tasks bounty_s_115602 --worker build/core-worker/Ninja3Worker.exe --assets dist/Ninja3Assistant/worker/assets
```

成功时，`passed` 为 `true`，四次点击依次为 `(155,675)`、`(1025,155)`、`(930,400)`、`(401,307)`。旧用例 `--tasks bounty_s` 对应另一次 14:47 的录制，最后一次点击预期为 `(382,307)`，需要该批次的原始三帧。
