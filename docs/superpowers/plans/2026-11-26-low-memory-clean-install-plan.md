# image-toolkit 低内存交付实施计划

## Goal

在 `perf/low-memory-clean-install` 分支上，降低大图压缩和 AI 抠图的运行内存峰值，加入统一图片资源预算和 300 MiB 大文件门禁，整理测试资源与安装卸载验收，并保留现有外部处理语义。

## Architecture

图片资源预算定义在 `ImageToolkit.Domain.Options`，配置器位于 `ImageToolkit.Infrastructure.Imaging`，元数据读取、预览、正式处理和 AI 引擎共享同一套限制。压缩编码保留质量搜索 API，但探测只返回长度；AI 引擎减少全尺寸副本并让预览先降采样。发布与安装验收由 `scripts/` 和 `installer/` 完成，测试资源集中在 `tests/UserAssets/`。

## 执行状态（2026-11-26）

原始步骤和代码示例保留用于追溯；没有逐字执行的示例命令不补勾。交付状态以此表、进度文件及 `docs/test.md` 的实际证据为准。

| 任务 | 状态与方案调整 |
| --- | --- |
| 1 大文件门禁 | 已实现；提交/推送钩子只查 blob 元数据，推送检查可达历史，测试图集中且忽略；阈值精确为 314572800 字节。 |
| 2 资源预算 | 已实现；预算在 Domain 以避免基础设施循环依赖。MaxMemoryRequest 限制单次分配，不使用原示例中误指 mmap 的字段。 |
| 3 压缩 | 已实现；选择临时文件探测长度，复用工作图，真实格式及大图比较通过。 |
| 4 AI/预览 | 已实现；合成 tensor、取消、方向、预览背景及模型互斥测试通过。生产模型大于 300 MiB，未加载验证。 |
| 5 队列与一致性 | 已实现；额外修复预约身份释放与 Canvas/单边放大的保守并发，独立审查回归闭环。 |
| 6 视觉 | 已实现；retail-link 配色、七尺寸矢量生成 ICO、静态纵深。软件渲染同机空闲工作集 444→123 MiB。 |
| 7 安装卸载 | 最终代码重新打包并实测通过；发现并修复 Closing 重入；五格式处理、正常退出及应用/数据/快捷方式/登记/进程清理均通过。 |
| 8 交付 | 网络图片 24 次、大图独立比较已完成；最终构建 0 警告/0 错误，全量 827 通过/5 跳过，App 独立复跑 335 通过/1 跳过。源码分组提交到功能分支，Git 记录为实际提交/远端状态依据。临时副本删除被自动审批拒绝，保留在忽略目录。 |

## Tech Stack

- .NET 10 / C# / WPF
- ImageMagick `Magick.NET-Q8-x64`
- ONNX Runtime / BiRefNet HR Matting
- xUnit
- PowerShell
- Inno Setup

## Spec

`docs/superpowers/specs/2026-11-26-low-memory-clean-install-design.md`

## Global Constraints

- 单个文件超过 300 MiB（314572800 字节）不得读入对话、加入 Git、上传 GitHub 或作为自动化测试输入。
- 不改变当前对外接口和用户可见处理语义，除非该行为是资源保护所必需。
- 不做与低内存、稳定性、安装卸载、目录清理和视觉交付无关的重构。
- 每个生产行为改动先写失败测试，再写最小实现。
- 运行时不引入常驻 3D 引擎；3D 感只通过 WPF 静态矢量、渐变和阴影实现。
- 真实模型和大图验收使用本地文件，不把原图内容或模型文件发送到对话。

### Task 1: 建立 300 MB 文件门禁和验收资源边界

**Files:**

- Create: `scripts/check-large-files.ps1`
- Modify: `scripts/test.ps1`
- Modify: `scripts/publish.ps1`
- Modify: `scripts/package.ps1`
- Modify: `scripts/download-acceptance-images.ps1`
- Modify: `.gitignore`
- Test: `tests/ImageToolkit.App.Tests/LargeFileGuardTests.cs`

**Interfaces:**

- `check-large-files.ps1` accepts `-Root`, `-MaximumBytes` (default `314572800`), and `-IncludeIgnored`.
- The script exits nonzero and prints only path and byte count for oversized files; it never reads file contents.
- Build, test, publish and package scripts call the guard before their main operation.

- [ ] **Step 1: Write the failing test**

Add a source contract test that verifies the guard default, the four script call sites, and the Git ignore entries:

```csharp
[Fact]
public void Delivery_scripts_enforce_the_300_mb_file_limit()
{
    var root = RepositoryRoot();
    var guard = File.ReadAllText(Path.Combine(root, "scripts", "check-large-files.ps1"));
    Assert.Contains("$MaximumBytes = 300MB", guard);
    foreach (var scriptName in new[] { "test.ps1", "publish.ps1", "package.ps1" })
    {
        var script = File.ReadAllText(Path.Combine(root, "scripts", scriptName));
        Assert.Contains("check-large-files.ps1", script);
    }
}
```

- [ ] **Step 2: Run the test and verify it fails**

Run:

```powershell
dotnet test tests/ImageToolkit.App.Tests/ImageToolkit.App.Tests.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false --filter FullyQualifiedName~LargeFileGuardTests
```

Expected: FAIL because the guard script and call sites do not exist.

- [ ] **Step 3: Implement the guard**

Use `Get-ChildItem -File -Recurse`, skip `.git`, `bin`, `obj`, `artifacts`, and downloaded user assets by default, compare `Length` to `300MB`, and throw a single actionable error. Add `tests/UserAssets/`, `tmp/`, and `artifacts/` to `.gitignore`. Update the download script to download to a temporary filename, reject `Content-Length` over the limit, check the final file length, and delete the temporary file on failure.

- [ ] **Step 4: Run the focused test and script**

Run the focused test, then:

```powershell
pwsh -File scripts/check-large-files.ps1
```

Expected: PASS and exit code 0.

- [ ] **Step 5: Commit**

```powershell
git add scripts .gitignore tests/ImageToolkit.App.Tests/LargeFileGuardTests.cs
git commit -m "build: enforce repository large-file limit"
```

### Task 2: Add the shared image resource budget

**Files:**

- Create: `src/ImageToolkit.Infrastructure/Imaging/ImageResourceBudget.cs`
- Modify: `src/ImageToolkit.Infrastructure/Imaging/MagickImageMetadataReader.cs`
- Modify: `src/ImageToolkit.Infrastructure/Imaging/MagickImageProcessor.cs`
- Modify: `src/ImageToolkit.Infrastructure/Imaging/MagickPreviewRenderer.cs`
- Modify: `src/ImageToolkit.Infrastructure.AI/OnnxBackgroundRemovalEngine.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/ImageResourceBudgetTests.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/MagickImageMetadataReaderTests.cs`

**Interfaces:**

Define:

```csharp
public sealed record ImageResourceBudget(
    int MaxWidth,
    int MaxHeight,
    long MaxPixels,
    long MaxAiTensorElements,
    int MaxResizeCandidates,
    long MagickMemoryBytes,
    long MagickMapBytes,
    long MagickDiskBytes)
{
    public static ImageResourceBudget Default { get; } = new(
        12000, 12000, 60_000_000, 64_000_000, 5,
        768L * 1024 * 1024,
        1024L * 1024 * 1024,
        2L * 1024 * 1024 * 1024);
}
```

Add `ValidateDimensions(int width, int height, string operation)` and `ValidateTensor(int width, int height, string operation)` methods that throw `InvalidDataException` with actual and allowed values.

- [ ] **Step 1: Write failing boundary tests**

Cover accepted dimensions, width overflow, pixel overflow, and AI tensor overflow:

```csharp
[Fact]
public void Rejects_dimensions_above_pixel_budget()
{
    var budget = ImageResourceBudget.Default with { MaxPixels = 100 };
    var exception = Assert.Throws<InvalidDataException>(
        () => budget.ValidateDimensions(11, 10, "导入"));
    Assert.Contains("像素数", exception.Message);
}
```

- [ ] **Step 2: Run focused tests and verify failure**

```powershell
dotnet test tests/ImageToolkit.Infrastructure.Tests/ImageToolkit.Infrastructure.Tests.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false --filter FullyQualifiedName~ImageResourceBudgetTests
```

Expected: compile failure because the budget type is missing.

- [ ] **Step 3: Implement and integrate**

Use `MagickImageInfo`/`Ping` available in the pinned Magick.NET version for metadata before full decode where possible. Validate dimensions after orientation metadata is resolved and before expensive operations. Configure ImageMagick resource limits once through a small internal configurator invoked by infrastructure startup. Pass the budget into metadata reader, processor, preview renderer and ONNX engine through optional constructors so existing dependency setup remains source compatible.

- [ ] **Step 4: Verify**

Run the focused tests and existing metadata/processor tests. Add a test that an oversized synthetic header returns a readable validation error without entering the full processing path.

- [ ] **Step 5: Commit**

```powershell
git add src tests
git commit -m "perf: add shared image resource budget"
```

### Task 3: Reduce compression probe allocations

**Files:**

- Modify: `src/ImageToolkit.Infrastructure/Imaging/CompressionSearchService.cs`
- Modify: `src/ImageToolkit.Infrastructure/Imaging/MagickCompressionEncoder.cs`
- Modify: `src/ImageToolkit.Domain/Options/CompressionOptions.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/CompressionSearchServiceTests.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/MagickCompressionEncoderTests.cs`

**Interfaces:**

Add a probe path that returns `long` only:

```csharp
private static long CountEncodedBytes(
    MagickImage source,
    OutputImageFormat format,
    int? quality,
    bool quantizePng);
```

`BuildResizeCandidates` must stop at `MaxResizeCandidates` and always include the minimum allowed candidate when it is different from the previous candidate.

- [ ] **Step 1: Write failing behavior tests**

Add tests that assert the candidate count is bounded and a test encoder/probe records no `byte[]` result for quality probes. Preserve the existing highest-quality and unmet-target assertions.

- [ ] **Step 2: Run focused tests and verify failure**

```powershell
dotnet test tests/ImageToolkit.Infrastructure.Tests/ImageToolkit.Infrastructure.Tests.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false --filter "FullyQualifiedName~CompressionSearchServiceTests|FullyQualifiedName~MagickCompressionEncoderTests"
```

Expected: the candidate-bound test fails against the unbounded implementation.

- [ ] **Step 3: Implement minimal changes**

Use a seekable counting stream for probes. If ImageMagick requires a real seekable backing store, use a same-directory temporary file and delete it in `finally`; do not call `ToArray()` during probes. Clone the transformed image once per search and set quality on the clone before counting. Keep final `byte[]` creation only for the selected quality. Normalize `MinimumScaleRatio` to `[0.05, 0.95]` and cap candidates at 5.

- [ ] **Step 4: Verify output semantics**

Run all compression tests and add a real JPEG/WebP smoke test using an in-memory generated image. Assert that final bytes decode, final size is within the target when reachable, and quality remains the highest reachable quality.

- [ ] **Step 5: Commit**

```powershell
git add src tests
git commit -m "perf: avoid compression probe byte allocations"
```

### Task 4: Reduce AI and preview memory

**Files:**

- Modify: `src/ImageToolkit.Infrastructure/Imaging/MagickPreviewRenderer.cs`
- Modify: `src/ImageToolkit.Infrastructure/Imaging/MagickImageProcessor.cs`
- Modify: `src/ImageToolkit.Infrastructure.AI/OnnxBackgroundRemovalEngine.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/MagickPreviewRendererTests.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/OnnxBackgroundRemovalEngineTests.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/MagickImageProcessorTests.cs`

**Interfaces:**

Keep `IBackgroundRemovalEngine.RemoveBackgroundAsync(Stream, Stream, ...)` unchanged. Add internal helpers:

```csharp
internal static void ApplyMask(MagickImage image, Tensor<float> tensor, CancellationToken cancellationToken);
internal static void DecontaminateSoftEdges(MagickImage image, CancellationToken cancellationToken);
```

- [ ] **Step 1: Write failing tests**

Add a preview test using a recording background removal engine that asserts its input dimensions do not exceed the preview geometry. Add mask tests for NaN rejection, single-channel alpha output, and cancellation during soft-edge traversal.

- [ ] **Step 2: Run focused tests and verify failure**

```powershell
dotnet test tests/ImageToolkit.Infrastructure.Tests/ImageToolkit.Infrastructure.Tests.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false --filter "FullyQualifiedName~MagickPreviewRendererTests|FullyQualifiedName~OnnxBackgroundRemovalEngineTests"
```

Expected: the preview dimension test fails because AI runs before preview resize.

- [ ] **Step 3: Implement preview-first downsampling**

Apply request aspect ratio and explicit resize, then resize a preview working image to the requested maximum dimensions before encoding the AI input. Dispose the preview/source working image as soon as the AI result is adopted. Keep the final preview resize as a safety check.

- [ ] **Step 4: Implement lower-copy mask processing**

Read the tensor once, clamp and validate in one pass, write a single-channel `byte[]`, and construct the grayscale Magick mask directly. Replace the full-image clone in `CreateInputTensor` with a single resized working image. Process soft edges in row blocks and check cancellation once per block. Dispose intermediate streams and images in the smallest possible scope.

- [ ] **Step 5: Invalidate model sessions**

Track the model path and last observed file stamp. If the path disappears or its length/last-write stamp changes, remove and dispose the cached session before creating the next one. Add disposal tests with a temporary fake model path and a test-only session factory seam if required by the current constructor.

- [ ] **Step 6: Commit**

```powershell
git add src tests
git commit -m "perf: reduce AI preview and mask allocations"
```

### Task 5: Bound queues, improve file consistency, and expose diagnostics

**Files:**

- Modify: `src/ImageToolkit.Application/Batch/BatchTaskCoordinator.cs`
- Modify: `src/ImageToolkit.Infrastructure/Logging/RollingFileLoggerProvider.cs`
- Modify: `src/ImageToolkit.Infrastructure/Files/FailedItemArchiver.cs`
- Modify: `src/ImageToolkit.Infrastructure/Files/OutputPathResolver.cs`
- Modify: `src/ImageToolkit.Application/Processing/ImageProcessingPipeline.cs`
- Test: `tests/ImageToolkit.Application.Tests/BatchTaskCoordinatorTests.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/RollingFileLoggerProviderTests.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/FailedItemArchiverTests.cs`
- Test: `tests/ImageToolkit.Infrastructure.Tests/OutputPathResolverTests.cs`

**Interfaces:**

- Batch queue capacity equals `Math.Max(4, workerCount * 2)` and is observable through a diagnostic property.
- Failed archive writes use `<name>.tmp-<guid>` in the destination directory, then `File.Move(..., overwrite: false)` after length verification.
- Output reservations use a dedicated application suffix and cleanup only removes reservations owned by the application.

- [ ] **Step 1: Write failing tests**

Add a coordinator test that enqueues more work than capacity and verifies producer backpressure. Add an archiver test that no final destination is visible when a copy fails. Add a resolver test for stale reservation cleanup. Add a logger test that a burst does not create one file handle per entry.

- [ ] **Step 2: Run focused tests and verify failure**

Run the four affected test classes. Expected: new assertions fail against the current unbounded/nonatomic behavior.

- [ ] **Step 3: Implement**

Use bounded `Channel<T>` with `FullMode.Wait`, reuse one writer in the logger and flush batches, copy archives with a buffered stream and atomic move, and clean only known reservation/temp suffixes under the output directory. Record queue length, dropped log count and stage duration through existing logging abstractions.

- [ ] **Step 4: Verify**

Run affected tests and an application test that cancellation stops production and does not start another item.

- [ ] **Step 5: Commit**

```powershell
git add src tests
git commit -m "fix: bound batch resources and make archives atomic"
```

### Task 6: Apply the visual system and create the icon

**Files:**

- Modify: `src/ImageToolkit.App/Resources/Colors.xaml`
- Modify: `src/ImageToolkit.App/Resources/Colors.Dark.xaml`
- Modify: `src/ImageToolkit.App/MainWindow.xaml`
- Modify: `src/ImageToolkit.App/Assets/ImageToolkit.ico`
- Modify: `scripts/generate-icon.ps1`
- Test: `tests/ImageToolkit.App.Tests/UiPolishTests.cs`
- Test: `tests/ImageToolkit.App.Tests/UiPolishRenderTests.cs`

**Interfaces:**

Preserve existing resource keys used by XAML. Add semantic brushes for the blue-violet background, cyan highlight, warm warning and static depth surfaces. Keep `AssistantEntryButton` as a low-cost vector composition with no timer or 3D runtime.

- [ ] **Step 1: Write failing source contract tests**

Assert the resource dictionaries contain the new semantic keys, the main window references dynamic resources, and the icon generator produces all required sizes.

- [ ] **Step 2: Run focused tests and verify failure**

```powershell
dotnet test tests/ImageToolkit.App.Tests/ImageToolkit.App.Tests.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false --filter "FullyQualifiedName~UiPolishTests|FullyQualifiedName~UiPolishRenderTests"
```

- [ ] **Step 3: Implement**

Use the existing XAML gradients and orbit treatment as the starting point, consolidate colors into semantic resources, add subtle layered shadows/gradients to the workspace card, and generate a multiresolution ICO from a small SVG/PNG source. Keep hit-testable content and keyboard focus behavior unchanged.

- [ ] **Step 4: Verify**

Run UI source/render tests and inspect the generated icon dimensions. Confirm no new runtime package or large binary is added.

- [ ] **Step 5: Commit**

```powershell
git add src scripts tests
git commit -m "style: refine image toolkit visual identity"
```

### Task 7: Make packaging and clean uninstall executable

**Files:**

- Modify: `installer/ImageToolkit.iss`
- Modify: `scripts/publish.ps1`
- Modify: `scripts/package.ps1`
- Create: `scripts/verify-installation.ps1`
- Modify: `docs/releases/v3.2.0-installation.md`
- Test: `tests/ImageToolkit.App.Tests/InstallerScriptTests.cs`

**Interfaces:**

`verify-installation.ps1` accepts `-InstallerPath`, `-InstallRoot`, and `-KeepUserData`; it returns nonzero on a missing executable, failed start, unexpected shortcut, remaining process, or unsafe residue. It must never delete outside the generated temporary root and fixed application data paths.

- [ ] **Step 1: Write failing tests**

Extend installer source tests to require:

```csharp
Assert.Contains("verify-installation.ps1", packageScript);
Assert.Contains("ImageToolkitSetup.exe", verifyScript);
Assert.Contains("Remove-Item", verifyScript);
Assert.Contains("ExpandConstant('{localappdata}\\ImageToolkit')", installer);
```

- [ ] **Step 2: Run focused tests and verify failure**

Run `InstallerScriptTests`; expected: failure until the verification script and package integration exist.

- [ ] **Step 3: Implement**

Publish without model weights, create the installer in `artifacts/installer`, run the local verification script against a temporary install root, start the app once, run a small generated image through the published executable path if the environment supports it, invoke the uninstaller with full cleanup selection, wait for process exit, and verify all app-owned paths are absent. Keep the interactive cleanup selection and make silent uninstall deterministic.

- [ ] **Step 4: Verify**

Run source contract tests. If Inno Setup is installed, run the full package and installation verification; otherwise record the missing tool as an environment limitation without claiming package success.

- [ ] **Step 5: Commit**

```powershell
git add installer scripts docs tests
git commit -m "build: add clean install verification"
```

### Task 8: Full regression and release evidence

**Files:**

- Modify: `docs/test.md`
- Modify: `README.md`
- Create: `tests/UserAssets/README.md`

- [ ] **Step 1: Run the complete non-user-asset suite**

```powershell
pwsh -File scripts/test.ps1 -Configuration Release
```

Expected: all existing tests pass with only the previously documented external-resource skips.

- [ ] **Step 2: Run the large-file guard**

```powershell
pwsh -File scripts/check-large-files.ps1
```

Expected: zero oversized files.

- [ ] **Step 3: Run user-asset checks when resources are available**

```powershell
pwsh -File scripts/download-acceptance-images.ps1 -OutputDirectory tests/UserAssets/downloaded -TargetCount 10
pwsh -File scripts/test.ps1 -Configuration Release -IncludeUserAssets
```

All downloaded files remain local and are checked against the 300 MB limit.

- [ ] **Step 4: Record evidence**

Record test counts, skipped external tests, package availability, install/uninstall results, and measured process memory for the available local images in `docs/test.md`. Do not include image bytes, model bytes, or large command output.

- [ ] **Step 5: Final review**

Run:

```powershell
git diff --check
git status --short
git log --oneline --decorate -12
```

Confirm the branch has no generated artifacts or files over 300 MB, then push the branch to GitHub if the configured remote permits it.
