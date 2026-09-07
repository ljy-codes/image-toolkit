# BiRefNet HR Matting Upgrade Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 将苏影枢从 BiRefNet 人像/通用双模型升级为单一 BiRefNet HR Matting 模型，并完成 CPU 真实推理验证。

**Architecture:** 保留旧枚举值用于 JSON 兼容，但在配置、预设和配置包边界将所有旧启用模式规范化为 `Automatic`。模型管理、UI 和推理引擎只暴露一个 HR Matting 模型；旧模型缓存保留但不再识别，用于旧安装包故障回退。推理输出按 `alpha` 名称解析并原样保留模型提供的连续 alpha。

**Tech Stack:** .NET 10、WPF、CommunityToolkit.Mvvm、Microsoft.ML.OnnxRuntime 1.23.2、Magick.NET、xUnit。

---

### Task 1: 单模型清单

**Files:**
- Modify: `src/ImageToolkit.Infrastructure.AI/AiModelManifest.cs`
- Modify: `src/ImageToolkit.Infrastructure.AI/LocalAiModelManager.cs`
- Modify: `tests/ImageToolkit.Infrastructure.Tests/LocalAiModelManagerTests.cs`

- [ ] 写失败测试，断言默认清单只有 `birefnet-hr-matting`，下载地址锁定转换提交 `f409feaf70d7e18c77c20d528647d42c814e97fa`，并使用预期大小和 SHA256。
- [ ] 运行 `dotnet test tests/ImageToolkit.Infrastructure.Tests/ImageToolkit.Infrastructure.Tests.csproj --filter "FullyQualifiedName~LocalAiModelManagerTests"`，确认因现有双模型清单失败。
- [ ] 将默认清单替换为 2048×2048 HR Matting 文件元数据，旧模型文件保持不动但不再识别。
- [ ] 将未知本地模型错误改为“不是当前版本支持的 BiRefNet HR Matting 模型”。
- [ ] 重跑定向测试并确认通过。

### Task 2: 配置兼容和单模型 UI

**Files:**
- Modify: `src/ImageToolkit.App/ViewModels/ProcessingSettingsViewModel.cs`
- Create: `src/ImageToolkit.App/Services/BackgroundRemovalModeCompatibility.cs`
- Modify: `src/ImageToolkit.App/ViewModels/ProcessingPresetViewModel.cs`
- Modify: `src/ImageToolkit.App/ViewModels/MainWindowViewModel.cs`
- Modify: `src/ImageToolkit.App/ViewModels/AiBackgroundRemovalViewModel.cs`
- Modify: `src/ImageToolkit.App/MainWindow.xaml`
- Modify: `tests/ImageToolkit.App.Tests/ProcessingSettingsViewModelTests.cs`
- Modify: `tests/ImageToolkit.App.Tests/AiBackgroundRemovalViewModelTests.cs`
- Modify: `tests/ImageToolkit.App.Tests/MainWindowLayoutTests.cs`
- Modify: `tests/ImageToolkit.App.Tests/MainWindowViewModelTests.cs`

- [ ] 写失败测试，断言模式列表只有关闭和自动、旧人像/通用配置回填为自动、所有预设和配置包中的旧值会规范化、模型 ViewModel 只有单模型状态和命令、XAML 不再包含双模型卡片。
- [ ] 运行对应 App 测试过滤器，确认因现有双模型 UI 和命令失败。
- [ ] 增加统一请求规范化函数，并在当前配置加载、预设加载/替换、配置包导入和导出边界调用；新请求不再产生 `Portrait` 或 `GeneralObject`。
- [ ] 将模型 ViewModel 改为单状态、单安装命令和单删除命令。
- [ ] 将 XAML 改为单模型安装区，保留导入、进度、取消和提示。
- [ ] 重跑定向 App 测试并确认通过。

### Task 3: HR Matting 输出契约和连续 alpha

**Files:**
- Modify: `src/ImageToolkit.Infrastructure.AI/OnnxBackgroundRemovalEngine.cs`
- Modify: `tests/ImageToolkit.Infrastructure.Tests/OnnxBackgroundRemovalEngineTests.cs`

- [ ] 写失败测试，断言 `[0.2,0.4,0.6,0.8]` 输出不会被 sigmoid/min-max 拉伸，轻微越界只截断，全半透明 matte 和小透明区域被保留，NaN/Infinity、非 `[1,1,H,W]` 输出和多个无 `alpha` 输出被拒绝。
- [ ] 运行 `dotnet test tests/ImageToolkit.Infrastructure.Tests/ImageToolkit.Infrastructure.Tests.csproj --filter "FullyQualifiedName~OnnxBackgroundRemovalEngineTests"`，确认失败原因对应现有后处理和输出选择。
- [ ] 所有非关闭模式统一选择 HR Matting 模型。
- [ ] 输出优先按 `alpha` 名称选择；仅单输出模型允许回退。
- [ ] 删除 sigmoid、min-max、小连通区域清理和高置信前景/背景门槛，保留有限值检查、`[0,1]` 截断和不改变 alpha 的边缘去污染。
- [ ] 捕获 `OutOfMemoryException`，转换为包含 16 GB 最低建议和 32 GB 推荐内存的可读错误。
- [ ] 重跑定向测试并确认通过。

### Task 4: 文档和模型来源

**Files:**
- Modify: `README.md`
- Modify: `docs/licenses/AI-MODELS.md`
- Modify: `docs/releases/v1.1.0.md`
- Modify: `进度.md`（仓库外）

- [ ] 将双模型说明改为单一 HR Matting 模型，记录 2048 输入、文件名、大小、SHA256、上游和 ONNX 转换来源。
- [ ] 明确模型不随产品分发，在线安装和本地导入继续双校验。
- [ ] 在进度记录中保留“未完成真实验证/未重新打包”状态，避免提前宣称精度改善。
- [ ] 运行 `rg -n "高精度人像模型|高精度通用模型|birefnet-portrait|birefnet-general" README.md docs src tests`，只允许兼容迁移和历史记录中的必要命中。

### Task 5: 真实模型下载和 CPU 验收

**Files:**
- Create outside Git: `D:\专用工具\图批处理\models\birefnet-hr-matting.onnx`
- Modify if needed: `tests/ImageToolkit.Infrastructure.Tests/AiAcceptanceTests.cs`

- [ ] 从锁定提交 URL 下载模型到临时文件：
  `https://huggingface.co/brurpo/onnx-models/resolve/f409feaf70d7e18c77c20d528647d42c814e97fa/background-removal/birefnet-hr-matting/fp32/model.onnx?download=true`。
- [ ] 计算并核对文件大小 `932150975` 和 SHA256 `A548A1F3307250766BEF50B174026B3CFA39A695BC1E42EC131C14FE82797FFD`。
- [ ] 使用 ONNX Runtime 读取 metadata，确认输入 `image [1,3,2048,2048]`、输出 `alpha [1,1,2048,2048]`。
- [ ] 使用 `测试图` 执行冷启动、热推理、连续 3 张常规图片，并单独执行一张 4K 图片，记录耗时、`PeakWorkingSet64`、`PrivateMemorySize64`、系统可用内存、输出 PNG 和 alpha 分布。
- [ ] 若发生 OOM、峰值私有内存超过 20 GB、系统可用内存低于 3 GB，或连续处理内存增长超过 10%，停止发布打包。
- [ ] 目视检查输出主体、边缘和透明区域，不把“运行成功”写成“精度问题解决”。

### Task 6: 全量验证和交付决策

**Files:**
- Modify: `进度.md`

- [ ] 运行 `dotnet test ImageToolkit.sln -c Release --no-restore`，确认 0 失败。
- [ ] 运行 `dotnet build ImageToolkit.sln -c Release --no-restore`，确认 0 警告、0 错误。
- [ ] 运行 `git diff --check`。
- [ ] 检查 `git status --short` 和完整差异，确认没有模型文件、安装包或用户数据进入 Git。
- [ ] 仅在真实推理和全量验证通过后决定版本升级和重新打包；若 CPU 资源不可接受，则记录阻塞，不生成错误交付物。
