# 图片资源探针

独立进程调用实际处理流水线，记录峰值工作集、每 20 ms 采样的私有内存峰值、每张处理后的私有内存/托管内存、耗时、质量与输出大小。输出必须可完整解码并满足严格体积上限，未达标时允许返回 Unmet 且不生成输出文件。不加载模型。

从项目根目录执行：

```powershell
dotnet build tools/ImageToolkit.ResourceProbe -c Release -o artifacts/resource-probe
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll generate tests/UserAssets/downloaded/generated
dotnet artifacts/resource-probe/ImageToolkit.ResourceProbe.dll run tests/UserAssets/downloaded/generated/4000x3000.bmp artifacts/probe-output artifacts/probe.json Jpeg 3
```

生成目录中的文件、处理目录和报告路径必须是全新的；生成器只分配一个扫描行。支持 Jpeg、Webp、Png，严格目标为 8 MiB，关闭自动缩小，重复次数 1–10。支持已有网络图片作为输入。单个输入不得超过 300 MiB。

基线对比：将已检查大小的源码提交导出到忽略目录，以 `-p:ToolkitSourceRoot=<源码根目录> -p:DefineConstants=BASELINE_TOOLKIT` 构建探针到独立目录。基线不引用新资源预算 API；当前构建使用应用默认资源预算。两个版本在独立进程里处理同一份图片，避免把基线与当前输出混用。比较输出状态、尺寸、质量和字节数；峰值改善不能代替真实 AI 推理或异机验收。

源码放在 `tools/`，构建产物和 JSON 放在 `artifacts/`，图片放在 `tests/UserAssets/downloaded/`。结果摘要统一写入 `docs/test.md`。
