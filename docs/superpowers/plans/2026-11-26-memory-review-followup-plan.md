# 更新评审内存修复 Implementation Plan

> **For agentic workers:** 使用 `superpowers:dispatching-parallel-agents` 并行处理互不重叠的写集；主线程逐项集成和验证。

**Goal:** 移除未达标最终编码及完整结果字节数组，降低 AI/预览重叠峰值，补资源与文件生命周期验证。

**Architecture:** 文件流拥有编码结果；现有原子写入器与完整解码校验保持。保留 AI Stream 接口，提前释放调用方图像；预览按比例限制解码；模型状态与变更互斥。

**Tech Stack:** .NET 10、WPF、Magick.NET Q8 14.10.2、ONNX Runtime、xUnit、PowerShell。

**Spec:** `docs/superpowers/specs/2026-11-26-memory-review-followup-design.md`

## Global Constraints

- 单文件超过 300 MiB（314572800 字节）仅检查元数据，不能读取、上传、提交或拆分绕过。
- 保留默认完整解码校验、严格体积目标、无覆盖写入和原子替换。
- 不改变配置/数据库契约，不加载生产模型，不合并 master，不创建 Release。
- 测试证据统一追加 `docs/test.md`；构建与资源产物不进入 Git。

## 任务 1：编码结果和源图生命周期

Files: `MagickCompressionEncoder.cs`、新 `EncodedImageData.cs`、`MagickImageProcessor.cs` 及编码/处理器测试。

Interface: `EncodedImageData : IDisposable` 提供 `Length`、`HasContent`、`CopyToAsync(Stream, CancellationToken)`，保留尺寸/质量/状态属性；`EncodeAsync` 返回拥有临时文件的结果。

- [x] 编码分配先 RED（46,436,864 字节）；补 JPEG/WebP/PNG 不可达目标无内容、实际候选长度一致和成功结果完整解码回归。
- [x] Dispose 后复制失败、取消复制不生成目标、损坏/错误尺寸/错误格式/截断格式输出拒绝回归通过。
- [x] GREEN：未达标返回 probe 长度；最终编码写临时流且不克隆工作图，探测流每次 `SetLength(0)` 和 `Position=0`。
- [x] GREEN：processor 使用 `using` 编码结果并通过 `CopyToAsync` 写入；AI 输入序列化后立即释放源图。
- [x] 编码/processor/原子写入/资源定向44项通过；随后增加自动缩小/截断场景并纳入全量，实际日志见 docs/test.md。

## 任务 2：预览解码预算

Files: `MagickPreviewRenderer.cs`、`PreviewViewModel.cs`、必要采样 helper 和对应测试。

- [x] RED：真实 JPEG 采样、小图放大/竖图越界复现；补 EXIF、极端比例、几何和 Bitmap 上限回归。
- [x] GREEN：JPEG 使用读设置采样；WPF 依据比例选择宽或高限制，不放大小图。
- [x] renderer14项、ViewModel最终7项通过，旧 Bitmap 可回收；记录其他格式仍可能完整解码。

## 任务 3：AI 输入和模型身份

Files: `OnnxBackgroundRemovalEngine.cs`、`LocalAiModelManager.cs` 及对应测试。

- [x] RED：应用内替换身份、状态互斥、取消等待及预处理分配共6项复现。
- [x] GREEN：安装版本参与身份，状态读取受 lease 保护，避免 lease 内重入死锁。
- [x] GREEN：张量输入不再克隆完整原图，保持通道、归一化和 alpha 语义。
- [x] 合成输入/遮罩/模型管理43项通过；真实模型一律登记未执行。

## 任务 4：文件和队列长尾

Files: `OutputPathResolver.cs`、`FailedItemArchiver.cs`、`BatchTaskCoordinator.cs`、BatchSummary 必要属性及对应测试。

- [x] RED/GREEN：预约清理有界，保留跨进程与实例身份保护。
- [x] RED/GREEN：归档清理失败不掩盖主异常。
- [x] RED/GREEN：未知总量的惰性枚举明确已枚举量；列表原有总量不变。
- [x] RED/GREEN：并发采用固定保守预算，显式空闲内存provider只可下调；实测并记录吞吐取舍。

## 任务 5：原生资源边界、资源矩阵与交付

Files: `ImageResourceBudget.cs`、`ImageResourceBudgetConfigurator.cs`、资源测试、`tools/ImageToolkit.ResourceProbe/`、`docs/test.md`。

- [x] 复核包内 XML 的线程、ListLength、MaxProfileSize API；限制和直接入口初始化已验证。
- [x] 扩展探针参数覆盖自动缩小、请求 worker、连续轮次/冷却/取消/JPEG预览；使用新目录，输入均小于 300 MiB。
- [x] 完成本机6组双版本矩阵和48 MP JPEG预览，记录峰值、轮次结束和自然冷却内存；不把Unmet算作成功输出。
- [x] 构建0警告0错误，全量893通过/0失败/5跳过；独立审查发现的首次自定义预算和EXIF轴限制已修复，并一行修复基线原有EXIF=7虚拟画布裁剪错误。
- [x] 重新打包、实际安装启动处理并卸载；本轮安装无残留，历史空目录清理被审批拒绝后保留；安装包两份 SHA256 一致。
- [x] 更新用户指定目录中的安装包，89,052,901字节；最终代码为 `e2e5f53`，安装/交付证据见 `docs/test.md`。
- [x] 全工作区（含忽略目录）大文件元数据门禁、`git diff --check`；生产改动已分成编码资源、预览AI、文件批次三组提交。

交付收尾：将本设计、计划及验收记录归档提交，正常推送 `perf/low-memory-clean-install`，再检查远端 HEAD 与本地一致。实际提交与推送状态以 Git 记录及最终交付说明为准；不合并 master、不创建 Release。

## 阶段状态

- 已确认：编码结果数组和Unmet最终编码已移除；源图等待AI前释放；默认路径、严格目标和原子替换回归通过。
- 已修改：编码/processor/资源、预览、AI模型身份与预处理、文件/批次、探针及对应测试；详见 docs/test.md 的逐组清单。
- 当前方案：实现、全量验证和实际安装卸载结束，最终安装包已交付用户目录，大小和哈希均独立复核。
- 归档：生产代码三组提交，验收报告记录最终安装证据、完整哈希、兼容性和未验收范围；文档随交付收尾提交。
- 风险：PNG量化/WebP峰值未明显下降；降低并发使自动缩小耗时增加约66%；真实AI、长期稳定、异机、DPI与目录压力未验收；被审批拒绝的历史空目录和旧临时目录保留。
- 最终门禁：提交/推送钩子检查大文件，远端HEAD须与本地一致，用户安装包SHA256须与交付回执一致；保留功能分支和工作区供后续评审。
