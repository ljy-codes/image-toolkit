# BiRefNet HR Matting 单模型升级设计

## 目标

将现有 BiRefNet 人像/通用双模型替换为单一 `BiRefNet_HR-matting` 模型，优先提升发丝、毛绒和半透明边缘的 alpha 质量。应用不增加模型切换入口，普通图片处理和 M/K 目标大小功能保持不变。

## 已确认约束

- 当前为单用户场景，直接升级，不做灰度、回退开关或双模型并存。
- 首轮只使用 ONNX Runtime CPU Provider，不同时引入 OpenVINO。
- 模型不随安装包、Git 或 GitHub Release 分发。
- 保留在线安装、本地导入、大小校验、SHA256 校验、取消和原子替换。
- 缺少用户失败样本时可以验证兼容性和运行资源，但不能宣称实际精度问题已解决。

## 模型来源与契约

- 上游权重：`ZhengPeng7/BiRefNet_HR-matting`，MIT。
- ONNX 转换：`brurpo/onnx-models` 提交
  `f409feaf70d7e18c77c20d528647d42c814e97fa` 中的 FP32 转换。
- 上游权重 revision：
  `5d6b6f8adcb5b417c871b1d84ceaae9871355b7f`。
- 转换脚本：`BRP_AI_HUB/tools/Export-BackgroundRemovalOnnx.py`。
- ONNX opset：20。
- 输入：`image`，`float32[1,3,2048,2048]`。
- 预处理：RGB、缩放到 2048×2048、ImageNet mean/std。
- 输出：`alpha`，`float32[1,1,2048,2048]`，已执行 sigmoid。
- 文件名：`birefnet-hr-matting.onnx`。
- 文件大小：`932150975` 字节。
- SHA256：`A548A1F3307250766BEF50B174026B3CFA39A695BC1E42EC131C14FE82797FFD`。

ONNX 转换不是上游作者直接发布的官方文件，因此应用继续只提供下载和校验，不重新分发模型。交付文档必须记录转换来源、上游提交和哈希。

## 兼容方案

`BackgroundRemovalMode` 的旧枚举值继续保留，避免旧 JSON 配置反序列化失败。界面只展示：

- `Disabled`：关闭。
- `Automatic`：高精度 AI 抠图。

读取旧配置时，`Portrait` 和 `GeneralObject` 统一映射为 `Automatic`。构建新请求时只产生 `Disabled` 或 `Automatic`。推理引擎对所有非关闭值使用同一个 HR Matting 模型。

旧模型文件不再被当前版本识别或使用，界面也不提供切换入口。以下旧缓存不自动删除，用于用户使用旧安装包故障回退：

- `birefnet-portrait.onnx`
- `birefnet-general.onnx`

用户可通过旧版本模型管理、卸载时选择删除用户数据，或手工清理旧文件。当前版本只管理 `birefnet-hr-matting.onnx`。

## UI 与模型管理

AI 设置区只保留一个模型状态、一个安装/重装按钮、一个删除按钮和现有本地导入入口。下载确认显示约 889 MB、Hugging Face 来源、第三方 ONNX 转换说明、MIT 上游许可、本地保存和离线推理。

ViewModel 只查询、安装和删除 `birefnet-hr-matting`。本地导入只识别当前单模型，未知或旧模型给出明确拒绝提示。

## 推理与遮罩后处理

输入必须是单个 `float32[1,3,H,W]` NCHW RGB 张量，尺寸继续从 ONNX metadata 读取，候选模型应解析为 2048×2048。输出优先按名称 `alpha` 获取；不存在时，仅在模型恰好只有一个输出时使用该输出，否则报错。输出必须是单通道 `[1,1,H,W]`。

模型输出已经是 sigmoid alpha，禁止再次执行 sigmoid 或全幅 min-max 归一化。逐值拒绝 NaN/Infinity，仅对有限轻微越界值做 `[0,1]` 截断。移除小连通区域清理和原有“必须同时存在高置信前景/背景”的质量门槛，避免误删发丝、小透明区域和合法的全半透明 matte。边缘去污染只调整 RGB，不改变 alpha，继续保留。

## 错误处理

- 模型输入不是单个 NCHW RGB 张量时，抛出可读的模型契约错误。
- 输出缺失、输出数量不明确、维度不合法或包含 NaN/Infinity 时拒绝处理。
- 下载安装继续采用临时文件、大小和 SHA256 校验、sidecar 先提交、模型后替换。
- 取消、校验失败和提交失败时保留现有可用模型。

## 验证

1. 测试先行覆盖单模型清单、旧配置规范化、单模型 UI 和命令、旧缓存不清理、alpha 不再 min-max、输出选择和异常输出。
2. 运行 Infrastructure、App 和全量自动化测试。
3. 下载真实 ONNX，核对大小、SHA256、输入输出 metadata。
4. 使用 `测试图` 执行冷启动、热推理、连续 3 张常规图片，并单独执行至少一张 4K 图片，记录耗时、`PeakWorkingSet64`、`PrivateMemorySize64`、系统可用内存、输出尺寸和 alpha 分布。
5. 对真实输出进行目视检查；没有用户失败样本时只结论为“模型可运行并完成兼容适配”。
6. 发布阻塞条件：发生 OOM、32 GB 验收机峰值私有内存超过 20 GB、系统可用内存低于 3 GB、或连续 3 张后的私有内存较首次热推理结束后持续增长超过 10%。
7. 运行时捕获 `OutOfMemoryException` 并提示 HR Matting 需要较高内存；不使用不可靠的硬编码启动前内存预检。最低建议内存暂定 16 GB，推荐 32 GB。
8. 验证通过后再升级版本、发布、自包含构建和安装包，旧安装包保留为回退备份。

## 非目标

- OpenVINO、DirectML 或 GPU 加速。
- 多模型选择、旧模型回退按钮或灰度发布。
- 自动下载模型到安装包。
- 与本次模型替换无关的 L1-L11 风险修复。
