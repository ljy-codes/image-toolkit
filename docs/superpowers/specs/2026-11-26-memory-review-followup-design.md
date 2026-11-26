# 更新评审后的内存修复设计

基线为 `perf/low-memory-clean-install@6a8851e`。依据用户更新的 `D:\专用工具\苏影枢\image-toolkit\优化点.md`，用户已授权开始处理。继续使用现有隔离工作区。

## 范围与约束

- 先解决编码、AI 所有权、预览和文件生命周期，再补资源矩阵与安装验收。
- 保留输出命名、严格体积目标、原子替换和默认完整解码校验；不把 Ping 当作完整性校验。
- 不引入数据库迁移、后台服务或新的常驻图形引擎。
- 单文件超过 300 MiB（314572800 字节）仅检查元数据；不得读取、上传、提交或拆分绕过。生产 ONNX/GGUF 不作为本轮输入。
- 主体类型选择、交互蒙版编辑和图片 3D 输出属于不同新能力，当前没有明确的算法、模型及交互契约，单独登记，不借此扩大内存修复。

## 调用关系与所有权

`BatchTaskCoordinator → ImageProcessingPipeline → MagickImageProcessor → MagickCompressionEncoder → IAtomicFileWriter`。

编码器改为返回拥有临时文件流的 `EncodedImageData`，包含长度、最终尺寸、质量和搜索状态。调用方必须 Dispose 结果。未达标只返回 probe 长度，无最终编码内容；成功结果通过有限缓冲复制到原子写入器，再完整解码校验。编码器可以在最后一次写入时修改工作图格式和质量，调用方之后释放工作图，不再使用其像素。质量搜索复用一个临时文件，并在每次写前截断和归零，避免尾部残留。

`MagickImageProcessor → IBackgroundRemovalEngine → OnnxBackgroundRemovalEngine` 的流契约保留。调用方写完临时 PNG 即释放源像素，再等待推理；AI 内部避免为输入张量克隆完整源图。真实模型质量、原生中间张量和生产峰值仍需独立验证。模型状态和变更使用同一 lease，安装生成的身份标识参与 Session 失效。

`PreviewViewModel → MagickPreviewRenderer / BitmapImage`：按格式能力在读取阶段提供采样尺寸，并保留方向和几何语义；WPF 同时受最大宽、高及像素预算约束。不能声称每种格式都支持解码期采样。

## 分工

- 主线程：编码及 processor、资源限制、资源探针、集成与交付。
- 预览：renderer、PreviewViewModel 及对应测试。
- AI：引擎内部输入与模型管理及对应测试。
- 文件/批次：预约清理、归档异常、未知总量及并发预算及对应测试。

写集不重叠；共享契约调整由主线程统一集成。

## 验证与风险

每组行为先失败回归再修复，保存日志到忽略的 `artifacts/`。完整回归保留旧基线 827 通过/5 跳过的记录，本轮数量按实际执行追加 `docs/test.md`。

资源矩阵覆盖 JPEG/WebP/PNG、自动缩小开关、成功/Unmet、请求 1/2/4 worker、连续处理与取消。实际 worker 应由预算限制，不能把请求 4 当成实际同时运行 4。本机不能替代 16/32 GB 异机或真实 AI 验收。保留持久化 flush 语义，新增临时文件 I/O 取舍必须记录。
