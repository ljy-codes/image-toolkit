# 开发自测记录

## RELEASE-3.2.0-20260924｜发版验证

用户确认打包并发布 GitHub Release。远端原最新版为 v3.1.0（提交 `d28f59d`），本轮新增功能按 v3.2.0 发布，不覆盖旧标签。

- 版本同步：应用、助手工作进程、界面标识、安装脚本、产品手册及版本断言更新为 3.2.0；增加版本说明和安装说明。
- 冻结源码前重跑 Release 全套：**763 通过、0 失败、11 条条件跳过，共 774 条**。Domain 4、Application 22、Infrastructure 410+11 跳过、App 327。
- 真实 Qwen3 验收使用本轮新构建的助手进程：五个场景全部通过，人工逐条阅读了最终回答，压缩、背景、长期偏好、临时硬限制及抢占后单句展示符合预期；模型源文件保留，临时模型副本已清理。
- Inno Setup 首次完整编译成功；核对应用/工作进程/安装程序数值版本，确认自包含运行时、ONNX/SQLite/Magick 本机文件及助手分发文件存在，未包含 `.gguf` / `.onnx` 权重。该检查不等于异机依赖加载或实际安装成功。
- 深浅色离屏渲染测试通过。诊断截图使用测试桩中的固定版本/系统信息，不代表真实 Windows 10 验收。
- 源码冻结后从发布提交重新打包，最终安装包哈希、运行验证、远端附件大小/摘要和发布状态记录于 `artifacts/release-v3.2.0`；GitHub Release 附带 `SHA256.txt`。
- 不在开发机自动安装或卸载应用；不操作真实用户知识库。仅整理交付目录，旧交付四件套归档后保留最新版四件套。

条件跳过范围仍为两条生产在线下载、两条真实图库、七条 ONNX 抠图/性能测试。另一台 Windows 10 20H2 尚未复测；发布说明明确保留这些验证限制和未签名风险。无数据库迁移、无新依赖，既有数据结构/卸载保留策略不变。

以下为此前源码优化阶段记录，所述“未打包、版本仍为 3.1.0”仅指该阶段，不代表本次发版状态。

## 2026-09-24｜USABILITY-20260924｜离线助手易用性与本机诊断

### 最终结论
**本轮源码与本机回归通过；整版异机验收仍不完整。**
- 最终 Release 构建/测试退出 0：**763 通过、0 失败、11 条条件跳过，共 774 条**。
- 已显式启用本机 Qwen3-4B 真实验收：5 个场景、模型导入、图片任务抢占后恢复全部通过；人工阅读确认背景建议、临时上限及单句展示符合本轮目标。
- 原 GGUF 保留、测试临时模型目录已清理；未下载模型、未修改用户知识库。
- 深浅色偏好与诊断离屏渲染通过，并检查了生成截图；正式安装包、版本号和 GitHub 均未变更。
- 11 条跳过为 **2 条在线大模型下载验收、2 条真实图片语料测试、7 条真实 ONNX 抠图/性能验收**，本轮未配置相应环境。Win10 20H2 故障电脑未在本机，仍需实机验收，不能宣称该故障已修复。

### 范围与边界
- 基线：`d28f59d`；开发分支：`codex/offline-assistant-usability`；版本号暂保持 3.1.0。
- 三项需求：本机故障诊断、切题简短回答、可编辑偏好卡片。
- 仅修改源码和隔离测试数据；未操作实际用户知识库、安装目录、正式交付包或 GitHub Release。
- 无外部数据库、Redis、MQ、账号、云端推理或自动参数执行，因此这些维度不适用。
- 本文件为当前项目首份统一自测记录；历史 Release 记录不计作本轮执行证据。

### 分层覆盖与当前状态
| 维度 | 验证内容 | 状态 |
| --- | --- | --- |
| 回答契约 | 严格 JSON、合法引用、安全约束先于相关性过滤 | 通过 |
| 回答相关性 | 压缩不附带 PNG、格式不附带放宽体积、单句与折叠说明、无关原因拒绝 | 通过，含真实回答人工复核 |
| 偏好生命周期 | 编辑确认、取消、重新读取、临时覆盖、未知自定义文本保留 | 通过 |
| SQLite 原子性 | 比较确认快照，事务替换，失败回滚，其他种类不变 | 通过，真实隔离 SQLite |
| 并发/取消 | 偏好变更使旧回答和确认缓存失效，诊断取消与图片任务优先 | 通过，含反向退出竞态 |
| 本机诊断 | 原生库、内存、模型缺失/无效分类，文件检查与推理能力区分 | 分类/本地检查通过；真实故障机未执行 |
| 隐私/导出 | 用户主动检查、预览、导出，白名单内容，无路径/异常正文/知识 | 通过，隔离文件系统 |
| 界面 | 深浅色、紧凑尺寸、长文本、可见入口、折叠说明 | 离屏布局/截图通过；未执行安装包人工点击验收 |
| 真实模型 | 本机 GGUF + 真实隔离 Worker，5 个场景与取消抢占 | 通过 |
| 异机兼容 | 用户此前 Windows 10 20H2 的原生库失败 | 未执行：本机无法替代故障电脑验收 |

### 执行尝试
1. 回答展示 RED：`AssistantAnswerPresentationTests` 因缺少四参数 `Check` / `Details` 编译失败，确认测试覆盖尚未实现的接口。后续将在实现完成后运行完整定向与全量回归。
2. 回答展示第一轮：129 条中 128 通过、1 失败；复现透明背景问题误接收运行库原因。移除裸“背景”对抠图主题的匹配后，定向回归 **129 通过、0 失败**，证据 `tests/ImageToolkit.App.Tests/TestResults/usability-answer-green.trx`。
3. 独立静态审查发现常用“放大/缩小”漏匹配、三步骤截断丢核心操作、单句要求否定/同义表达问题；已追加回归测试，待执行与修复，不将静态发现计作已验证通过。
4. 独立构建执行确认上述 **6 条失败**（`tmp/preference-b-app-green.log`）；修复后，包含展示/偏好/界面的定向集 **41 条通过**（`tmp/preference-b-ui-green.log`）。随后继续调整澄清提示位置，避免挤占三条操作步骤，最终状态以集成回归为准。
5. SQLite 偏好替换与既有存储回归 **40 条通过**（`tmp/preference-b-infra-green.log`）；偏好编辑与单句 VM 定向 **18 条通过**（`tmp/preference-b-app-narrow-green.log`）。独立审查另发现未知限制条件漏澄清、保存误取消模型导入，正在补回归修复。
6. 生产延迟知识库包装器转发测试先观察到 `NotSupportedException`，补转发后进入全量回归。独立构建复测偏好审查问题：新增 **6 条先失败后通过**，App 相关 **163/163**、Infrastructure 相关 **42/42**（`tmp/preference-b-review-{red,green}.log`、`tmp/preference-b-infra-final-green.log`）。
7. 首轮全量 Release：Domain **4**、Application **22**、Infrastructure **402**、App **320**，共 **748 通过、0 失败、12 条条件跳过**。证据：四个测试项目 `TestResults/usability-integration-first.trx`。之后继续处理诊断审查的退出期间新启动导出、图片像素异常误分类两项，最终状态以末轮回归为准。
8. 诊断复核修复：退出竞态 **2 条 RED**、异常分类 **4 条 RED**，独立 GREEN 为 Infrastructure **43/43**、App **50/50**。独立审查最终复核 **7/7 发现关闭**；静态复核不替代执行结果。
9. 本机 Qwen3-4B 首轮实际导入/推理、5 个问答场景和图片任务抢占均完成，含渲染 **7 条通过**（`usability-real-and-render.trx`、`artifacts/offline-usability-20260924/real-acceptance.json`）。人工阅读发现“明确询问背景”时 PNG 建议被展示过滤；模型实际草稿已正确选择 PNG。追加相同草稿回归，在 `usability-final.trx` 观察到 **1 条失败**，其余 761 通过、12 跳过。修正背景主题归属并强化真实测试断言，正在最终重跑；不将首轮结构断言通过当作语义完全正确。
10. 最终完整重跑结束：**763 通过、0 失败、11 跳过**，包含新增背景回归及强化后的真实模型验收，关闭第 9 步失败。证据为四项目的 `TestResults/usability-final-verified.trx` 与 `artifacts/offline-usability-20260924/real-acceptance-final.json`。Worker 本身源码无改动，复用既有本机完整发布目录；App/Domain/Infrastructure 均从本轮源码 Release 重建。`git diff --check` 无错误，仅既有行尾配置提示。

最终命令（从项目根目录执行；环境变量仅设置在测试进程中）：
```powershell
# 使用已有本地 GGUF 和完整 Worker，REPORT 必须为新文件；不下载。
$env:IMAGE_TOOLKIT_ASSISTANT_MODEL = '<已有本地GGUF绝对路径>'
$env:IMAGE_TOOLKIT_ASSISTANT_WORKER = '<已有完整Worker目录中的exe绝对路径>'
$env:IMAGE_TOOLKIT_ASSISTANT_REPORT = '<新验收报告绝对路径>'
dotnet test ImageToolkit.sln -c Release --no-restore -m:1 -nodeReuse:false `
  -p:UseSharedCompilation=false -p:NuGetAudit=false `
  --logger 'trx;LogFileName=usability-final-verified.trx'
```
本机还设置了项目内 `.dotnet-home`、`.nuget/packages` 及渲染输出目录；未修改全局配置。关闭 NuGetAudit 仅限此次命令，不代表已经执行新的依赖漏洞审计。

### 稳定回归入口
| ID | 场景 | 主要测试入口 |
| --- | --- | --- |
| REG-A1 | 切题压缩/格式/背景、步骤上限、单句正反语义 | `AssistantAnswerPresentationTests` |
| REG-A2 | 非法草稿/引用/越权建议先拒绝、最多一次修复 | `AssistantAnswerGuardTests`、`AssistantViewModelTests` |
| REG-P1 | 确认替换、未知旧偏好、取消与失效、不误取消导入 | `AssistantPreferenceEditingTests` |
| REG-P2 | 真实 SQLite 原子性、并发旧快照拒绝、取消/失败回滚、生产转发 | `AssistantPreferenceReplacementTests`、`DeferredKnowledgeStoreTests` |
| REG-D1 | 原生错误与模型/像素/内存错误区分，未知故障不编造 | `AiFailureDiagnosticsTests` |
| REG-D2 | 默认不收集，白名单报告，用户导出，取消/迟到结果/退出竞态 | `LocalAiDiagnosticsTests`、`AiLocalDiagnosticsViewModelTests`、`MainWindowViewModelTests` |
| REG-U1 | 中文下拉标签、紧凑入口、深浅色只读报告与滚动、默认折叠 | `AssistantPreferencePanelTests`、`UiPolishRenderTests` |
| REG-R1 | 真实 GGUF、临时固定上限、明确偏好、单句、抢占后恢复 | `AssistantRealAcceptanceTests`（必须显式配置本地模型和报告路径） |

### 修改文件与目的
以下路径相对于本项目根目录：
- 回答：`src/ImageToolkit.App/Services/AssistantAnswerGuard.cs`、`AssistantAnswerPresentation.cs`、`AssistantPromptBuilder.cs`、`ViewModels/AssistantViewModel.Answers.cs`：完整安全校验之后做相关性展示，详细说明保留在折叠参考中。
- 偏好：`src/ImageToolkit.App/Services/AssistantAnswerRules.cs`、`ViewModels/AssistantViewModel.cs`、`AssistantViewModel.Preferences.cs`、`Views/AssistantPanel.xaml`：确认卡片、临时限制、取消/修订号和界面。
- 持久化：`src/ImageToolkit.Domain/Assistant/AssistantContracts.cs`、`src/ImageToolkit.Infrastructure/Assistant/Knowledge/SqliteKnowledgeStore.cs`、`DeferredKnowledgeStore.cs`：兼容接口、单事务替换、生产包装器转发。
- 诊断：`src/ImageToolkit.Domain/Models/AiFailureDiagnostics.cs`、`AiLocalDiagnosticReport.cs`、`Interfaces/IAiLocalDiagnostics.cs`、`src/ImageToolkit.Infrastructure.AI/LocalAiDiagnostics.cs`、`src/ImageToolkit.Infrastructure/Imaging/MagickImageProcessor.cs`：错误分类与白名单本地检查。
- 诊断入口：`src/ImageToolkit.App/ViewModels/AiBackgroundRemovalViewModel.cs`、`AiBackgroundRemovalViewModel.Diagnostics.cs`、`MainWindowViewModel.cs`、`Services/DesktopFilePicker.cs`、`App.xaml.cs`、`MainWindow.xaml`：主动检查、预览/导出、关闭协调、DI 与默认折叠界面。
- 测试：对应 App/Infrastructure 新增回归，以及 `AssistantViewModelTests.cs`、`AssistantRealAcceptanceTests.cs`、`UiPolishRenderTests.cs`、`DeferredKnowledgeStoreTests.cs`；不修改正式交付或发布脚本。

### 数据一致性与回滚边界
- 偏好变更使用现有 SQLite 表，无 schema 版本升级、DDL 迁移或新增索引需求。
- 替换范围仅明确偏好（`kind=2`），不改变反馈、行为习惯或对话。
- 失败必须由同一事务回滚，不能先删后独立插入；提交后的人工撤销需重新确认保存，不应恢复整个数据库覆盖其他知识。
- 测试仅使用自建临时目录；报告与渲染存放于独立开发验收产物目录。

事务内部关键 SQL（由应用参数化执行，不是给用户手动清库的脚本）：
```sql
BEGIN;
-- 在同一事务读取完整 kind=2 快照并比较 ID/文本/时间/次数；不一致则拒绝。
DELETE FROM knowledge_texts WHERE kind=2; -- 外键级联仅移除对应偏好事件
INSERT INTO knowledge_texts(kind, normalized) VALUES(2, $text);
INSERT INTO knowledge_events(text_id, occurred_utc_ticks)
SELECT id, $time FROM knowledge_texts WHERE kind=2 AND normalized=$text;
COMMIT; -- 任一校验/插入/取消失败均 ROLLBACK
```
`knowledge_summary` 为视图，无需独立同步，沿用现有索引；无 DDL 回滚任务。成功提交后不保留无限增长的旧偏好备份，用户须明确确认替换范围。

### 已知风险与未完成事项
- 关键词主题识别不是任意自然语言理解；未知问题应澄清而非编造原因。
- 文件存在、架构匹配不能证明原生运行库实际可加载，不能据此宣称另一台电脑故障已修复。
- 本轮构建、测试、独立审查与本机 GGUF 验收已完成；真实抠图/大规模图库/在线下载与异机安装仍未验收，当前不是整版可发布结论。
