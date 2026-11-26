# 图片资源探针

独立进程调用实际处理流水线，记录峰值工作集、每 20 ms 采样的私有内存峰值、每张处理后的私有内存/托管内存、耗时、质量与输出大小。输出必须可完整解码并满足严格体积上限，未达标时允许返回 Unmet 且不生成输出文件。不加载模型。

从项目根目录执行：

```powershell
dotnet build tools/ImageToolkit.ResourceProbe -c Release -o artifacts/resource-probe
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll generate tests/UserAssets/downloaded/generated
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll run tests/UserAssets/downloaded/generated/4000x3000.bmp artifacts/probe-output artifacts/probe.json Jpeg 3
```

生成目录中的文件、处理目录和报告路径必须是全新的；生成器只分配一个扫描行。支持 Jpeg、Webp、Png，默认严格目标为 8 MiB，关闭自动缩小，重复轮数 1–10。每轮向实际批处理队列提交与请求 worker 数相同的项目，记录请求、预算允许和实际峰值并发。支持已有网络图片作为输入。单个输入不得超过 300 MiB。

```powershell
# 自动缩小、请求四 worker；大图会被预算降低实际并发。
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll run tests/UserAssets/downloaded/generated/4000x3000.bmp artifacts/resize-output artifacts/resize.json Jpeg 5 --auto-resize --workers 4 --target-bytes 2097152
# PNG 量化和不可达目标、取消边界。
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll run tests/UserAssets/downloaded/generated/1000x1000.bmp artifacts/png-output artifacts/png.json Png 5 --quantize --workers 2 --target-bytes 1
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll run tests/UserAssets/downloaded/generated/4000x3000.bmp artifacts/cancel-output artifacts/cancel.json Jpeg 1 --workers 4 --cancel-after-ms 100
# JPEG 预览独立进程连续测量（建议输入真实大幅 JPEG）。
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll preview tests/UserAssets/downloaded/source/large.jpg artifacts/preview.json 5
```

`--cooldown-ms` 为每轮结束后的自然冷却时间，默认 200 ms、范围 0–5000；结束另冷却 1 秒，不强制 GC。报告分别记录轮次结束、冷却后的私有内存，不能把有限轮次波动当作长期稳定证明。`--auto-resize`、`--quantize` 分别开启自动缩小和 PNG 量化；`--target-bytes` 必须大于零。未达到目标的 Unmet 单独记录，不算成功输出。取消可能等到当前原生调用返回后才生效。

基线对比：将已检查大小的源码提交导出到忽略目录，以 `-p:ToolkitSourceRoot=<源码根目录> -p:DefineConstants=BASELINE_TOOLKIT` 构建探针到独立目录。基线不引用新资源预算 API；当前构建使用应用默认资源预算。两个版本在独立进程里处理同一份图片，避免把基线与当前输出混用。比较输出状态、尺寸、质量和字节数；峰值改善不能代替真实 AI 推理或异机验收。

源码放在 `tools/`，构建产物和 JSON 放在 `artifacts/`，图片放在 `tests/UserAssets/downloaded/`。结果摘要统一写入 `docs/test.md`。
