# AI 抠图模型来源与分发范围复核

抠图来源复核日期：2026-09-07；文档边界更新：2026-09-08。

本文仅记录现有 **BiRefNet HR Matting ONNX 抠图模型**，不是 U-2-Net。3.0.0 新增离线 Qwen3 助手模型另见 [ASSISTANT-MODELS.md](ASSISTANT-MODELS.md)。

## 分发范围（不是 3.0.0 发布批准）

项目当前策略：即使后续发布主程序或安装包，也不得把模型权重打包进安装程序、源码仓库或 GitHub Release 附件。**3.0.0 仍为本地开发版本，尚未正式发布，未完成全部质量与发布验收。**

应用不会分发模型权重。原有抠图功能中，用户可主动从锁定提交的 Hugging Face 文件在线下载，也可选择通过可信渠道取得的本地 ONNX 文件。两种安装方式都必须通过固定文件大小和 SHA-256 校验，图片推理在本机执行。助手 GGUF 仅手动本地导入，不复用该在线下载入口。

## 上游项目

| 项目 | 用途 | 许可证 | 来源 |
| --- | --- | --- | --- |
| BiRefNet | `BiRefNet_HR-matting` 上游模型与训练代码 | MIT | https://github.com/ZhengPeng7/BiRefNet |
| brurpo/onnx-models | ONNX 转换脚本和固定权重文件 | 仓库内各模型沿用对应上游许可 | https://huggingface.co/brurpo/onnx-models |

当前 ONNX 文件来自 `brurpo/onnx-models` 的固定提交 `f409feaf70d7e18c77c20d528647d42c814e97fa`。转换脚本为 `BRP_AI_HUB/tools/Export-BackgroundRemovalOnnx.py`，使用 ONNX opset 20；脚本记录的上游 BiRefNet 修订为 `5d6b6f8adcb5b417c871b1d84ceaae9871355b7f`。上游模型采用 MIT 许可证，但产品仍不重新分发第三方权重。

## 当前下载文件

| 模型 | 锁定下载地址 | 大小 | SHA-256 |
| --- | --- | ---: | --- |
| `birefnet-hr-matting.onnx` | https://huggingface.co/brurpo/onnx-models/resolve/f409feaf70d7e18c77c20d528647d42c814e97fa/background-removal/birefnet-hr-matting/fp32/model.onnx?download=true | 932,150,975 字节 | `A548A1F3307250766BEF50B174026B3CFA39A695BC1E42EC131C14FE82797FFD` |

运行时契约：

- 输入：`image`，`float32[1,3,2048,2048]`，RGB，ImageNet mean/std 归一化。
- 输出：`alpha`，`float32[1,1,2048,2048]`，已经过 sigmoid，应用不得再次 sigmoid 或 min-max 拉伸。

## 风险控制

1. 安装包、源码仓库和 Release 附件均不包含 ONNX 权重。
2. 应用界面明确显示模型来源、固定 2048 输入和上游许可证。
3. 用户主动操作后才在线下载或选择本地模型，模型可在应用内删除。
4. 在线下载和本地导入都必须通过大小和 SHA-256 校验后才能安装；文件名不作为识别依据。
5. 本地导入仅复制用户选择的源文件，先写入临时文件并校验，再替换应用模型目录中的目标文件。
6. 应用和发布方不提供第三方模型文件中转；用户应确认本地文件来源可信。
7. 若未来需要随产品分发模型，必须重新确认权重再分发权利，并完成效果、性能与授权验收。

以上内容是工程发布范围复核，不构成法律意见。
