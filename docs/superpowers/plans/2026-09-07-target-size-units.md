# 目标大小 M/K 实施计划

**目标：** 目标大小只允许整数，M 为 1–10，K 为 1–1024，声明 1M = 1024K。

**已确认设计：** 默认 1M；数字框加单位下拉框。切换保留数字，超过新单位上限时截到上限（500K → 10M）。非法草稿提示且不能开始或重试；键入/粘贴过滤非 ASCII 数字。底层继续保存 TargetBytes，不改压缩算法或 JSON 结构。

**兼容策略：** 旧配置小于 1M 时用 K，否则用 M；不能精确表示的大小向下取整并限制在合法范围，显示修正提示。1024K 重新载入可显示为等价的 1M。非法编辑期间自动保存保留最近有效大小，方案保存/配置导出拒绝非法草稿。

**技术栈：** WPF / CommunityToolkit.Mvvm / xUnit。

## 执行顺序
- [x] 添加 XAML 绑定回归测试，执行并确认失败。
- [x] 替换 ProcessingSettingsViewModel 的浮点 MB 字段为整数文本与 M/K 单位；补边界、非法文本、换算、切换和旧配置测试。
- [x] MainWindow 增加单位选择、范围提示与输入/粘贴过滤；MainWindowViewModel 对开始、重试、预览和导出增加草稿校验。
- [x] 自动保存保留最后有效大小；ProcessingPresetViewModel 拒绝保存非法草稿。
- [x] Release 构建，全量自动化测试，检查 git diff；更新 README 和 CHANGELOG。
- [ ] 仅提交相关源码、测试和文档，推送 origin 当前分支并核对远端提交。不打包、不更新 Release。

## 验证
`dotnet test tests/ImageToolkit.App.Tests -c Release --no-restore -m:1 -p:UseSharedCompilation=false`

`dotnet build ImageToolkit.sln -c Release --no-restore -m:1 -p:UseSharedCompilation=false`

`dotnet test ImageToolkit.sln -c Release --no-build -m:1 -p:UseSharedCompilation=false`

风险：旧小数配置需要规范化；真实窗口交互需单独人工验收，不能用静态 XAML 测试冒充。

## 修改文件与原因

以下路径相对源码仓库 `D:\专用工具\图批处理\开发空间`：

| 文件 | 修改原因 |
| --- | --- |
| `src/ImageToolkit.App/MainWindow.xaml` | 整数框、M/K 选择、范围和换算说明、错误提示 |
| `src/ImageToolkit.App/MainWindow.xaml.cs` | 键入/粘贴过滤非 ASCII 数字 |
| `src/ImageToolkit.App/ViewModels/ProcessingSettingsViewModel.cs` | 移除浮点 MB 字段，接入字节转换 |
| `src/ImageToolkit.App/ViewModels/ProcessingSettingsViewModel.TargetSize.cs` | 单位、整数验证、切换和旧配置规范化，保留最后有效值 |
| `src/ImageToolkit.App/ViewModels/MainWindowViewModel.cs` | 开始/重试/导出校验，非法参数清空旧预览并提示 |
| `src/ImageToolkit.App/ViewModels/ProcessingPresetViewModel.cs` | 阻止保存或更新非法草稿 |
| `tests/ImageToolkit.App.Tests/TargetSizeTests.cs` | 单位换算、边界、非法字符、切换、旧配置测试 |
| `tests/ImageToolkit.App.Tests/MainWindowLayoutTests.cs` | UI 绑定及输入过滤事件静态测试 |
| `tests/ImageToolkit.App.Tests/MainWindowViewModelTests.cs` | 处理入口、预览回归，原测试迁移到整数 K |
| `tests/ImageToolkit.App.Tests/ProcessingSettingsViewModelTests.cs` | 默认参数恢复测试迁移 |
| `tests/ImageToolkit.App.Tests/ProcessingPresetViewModelTests.cs` | 非法草稿保存拦截测试 |
| `README.md`、`CHANGELOG.md` | 新功能和兼容规则说明，明确安装包未更新 |
| 本文件 | 实施与验证记录 |

## 审查修正

- 校验与压缩开关解耦，关闭压缩不能绕过整数规则。
- 无效参数时清空旧预览、停止加载提示，防止切换选中项后显示上一张图。
- 上述回归测试先复现失败，再修正。

## 2026-09-07 验证结果

- Release 构建：0 警告，0 错误。
- 全量自动化测试：Domain 4、Application 22、Infrastructure 84、App 82，共 192 通过，7 跳过，0 失败。
- 跳过项需要真实 AI 模型/图片集验收目录，当前未配置相关环境变量。
- git diff --check 无补丁格式错误；仅现有 LF/CRLF 转换警告。
- 未执行真实窗口交互验收，未打包，未更新 Release。
- GitHub 远端 master 在推送前与本地基线一致；本地全局代理不可用，仅当前网络命令关闭代理，不修改全局配置。
