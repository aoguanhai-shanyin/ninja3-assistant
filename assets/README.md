# 本地识别资源

公开仓库提供源码、OCR 模型准备工具和资源文件清单。游戏截图裁剪、卡牌图册、训练模型、录像派生数据及其元数据不随仓库分发。

OCR 使用 PaddleOCR 的 PP-OCRv6 small ONNX 检测、识别模型和配套字典。从项目根目录显式运行以下命令准备模型，无需安装 PaddlePaddle 或 OnnxOCR：

```powershell
python -m tools.models.stage_ocr_models
```

工具下载固定版本 `onnxocr-ppocrv6==0.0.1` wheel 到 `build/ocr-integration/`，校验 wheel 和三个模型资源的固定 SHA-256 后，提取到 `assets/ocr/ppocrv6-small/`。该目录同时保留 Apache-2.0 `LICENSE` 和记录官方模型版本、来源及哈希的 `source-manifest.json`；发布时应一起保留。模型文件不提交到 Git。已有 wheel 时也可用 `--wheel <本地wheel路径>` 离线准备。

在 `asset-manifest.json` 查看所需文件的相对路径、大小和参考 SHA-256。请从你有权使用的本地资源中准备这些文件，保持目录结构放入本目录，然后执行：

```powershell
python -m tools.build.check_assets
```

清单描述当前实现所需的参考资源；上述工具只准备开源 OCR 模型，不提供游戏素材下载。游戏内容与第三方模型分别遵循其权利方和上游许可，参见根目录 `THIRD_PARTY_NOTICES.md`。自行替换识别素材后，需要重新验证效果。资源不完整时，可以运行公开核心测试，不能直接运行完整游戏任务。
