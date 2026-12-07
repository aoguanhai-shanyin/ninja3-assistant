# 第三方内容

MIT 许可证用于本项目维护者原创的源码和文档，不把游戏、美术、商标或第三方模型重新许可为 MIT。

- 《忍者必须死3》及其相关游戏素材、角色、美术与商标属于各自权利方。本项目是非官方实验工具，不附带游戏安装包、解密资源、账号数据或原始素材。
- MuMu 模拟器及其 SDK 属于其提供方。仓库只包含接口调用代码，不附带 MuMu DLL、模拟器、ADB 可执行文件或 SDK 安装包；使用者自行安装并遵守相应条款。
- NumPy、OpenCV、ONNX Runtime、.NET、Windows App SDK 等依赖保留其各自许可证，通过包管理器安装。
- `worker/Vision/OnnxOcr.cs` 的检测、裁剪和解码流程移植自 [ok-oldking/OnnxOCR](https://github.com/ok-oldking/OnnxOCR/tree/6e266b8dae2109fc4e00fb527283f96197fc64b3)，遵循 Apache-2.0；C# 移植另外加入 CTC 字符位置映射。上游许可保留在 [worker/Vision/OnnxOcr.LICENSE](worker/Vision/OnnxOcr.LICENSE)，发布包中随 OCR 资源目录保留。
- OCR 使用 [PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR) 的 PP-OCRv6 small 官方 ONNX 检测、识别模型和配套字典，通过 [OnnxOCR 的 onnxocr-ppocrv6 0.0.1 分发包](https://pypi.org/project/onnxocr-ppocrv6/0.0.1/) 准备，遵循 Apache-2.0。`python -m tools.models.stage_ocr_models` 校验固定哈希，并在本地资源目录保留 `LICENSE`、`source-manifest.json`；包含这些模型的程序包应同时保留二者。模型权重和字典不提交到本仓库。
- 某些实验模型来自 Ultralytics 训练流程，原始素材还可能来自外部教学录像。训练权重、数据集、素材与相关本地元数据未提交。使用这些实验工具前，应自行核实上游模型及素材许可。
- 原始 Unity 游戏资源检查结果、抽样资源包和工具专用环境不随仓库发布。
