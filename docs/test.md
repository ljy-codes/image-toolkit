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

## 2026-11-26：低内存、视觉与干净卸载交付

### 范围与环境

- 分支：`perf/low-memory-clean-install`；图片资源比较基线：`0bb63ea`。
- Windows 本机、.NET 10 Release、Magick.NET Q8 x64 14.10.2；普通处理不加载模型。
- 代码按 `src/` 分层；测试源码在 `tests/`，下载图片在 `tests/UserAssets/downloaded/`，独立测量工具在 `tools/`，构建/验收产物在忽略的 `artifacts/`。
- 超过 300 MiB（314572800 字节）的单文件只检查元数据；未读取、上传、拆分或提交生产模型。安装包不含权重。
- 本轮不合并主分支，不创建正式 Release；历史测试结论保留在上文，不替代本轮证据。

### 原优化报告逐项落实

| 原项 | 修改与验证 |
| --- | --- |
| P0-1 压缩探测副本 | 探测临时文件只返回长度、复用工作图、最多五个缩放候选，最后才生成结果数组；真实格式回归和大图基线比较。 |
| P0-2 AI 全尺寸副本 | 张量输入直接缩放克隆、按行转换、单通道 mask、64 行软边分块，交接时释放源图；合成 tensor/遮罩回归，未跑生产模型。 |
| P1-1 导入完整解码 | `Ping` 获取元数据，EXIF 方向交换尺寸后校验；元数据与方向回归。 |
| P1-2 资源保护 | 12000×12000、6000 万像素和张量预算；裁剪/画布/缩放分配前校验、有限值与整数边界测试。Magick Memory 768 MiB、MaxMemoryRequest 256 MiB、Disk 2 GiB，不代表进程总量或 mmap 总量上限。 |
| P1-3 输出校验重叠 | 保留完整解码校验，但源图先释放；不降低损坏输出检出能力。 |
| P1-4 Session 生命周期 | 单 Session 按路径/长度/mtime 失效；模型操作与推理持同一 usage lease，替换前释放；模型管理与释放回归。 |
| P1-5 预览 | 先降采样再 AI，之后补画布；后台解码 BitmapImage 并 Freeze；尺寸、背景、取消回归。 |
| P1-6 批队列 | 有界 Channel、惰性生产、背压、取消尾部汇总与队列诊断；1000 项取消回归。AI 单 worker，普通任务按内存降并发。 |
| P1-7 日志 | 1024 条有界队列、64 条批写、按日复用 writer、丢弃计数、退出刷新；风暴与轮转回归。 |
| P2-1 SQLite | SQL 层筛选和 LIMIT；`ordinal_contains` UDF 保留 Unicode OrdinalIgnoreCase，原表、视图与索引不变。 |
| P2-2 归档原子性 | 同目录临时文件流复制、长度/flush 校验后无覆盖移动；失败/取消清理，保留源文件。 |
| P2-3 路径预约 | 带签名/PID/进程启动时间/GUID 的 sidecar 与持锁句柄；只回收可确认已退出的本应用预约，不碰用户空文件；实例身份释放避免旧任务误释放新预约。 |
| P2-4 归档取消 | 传递实际取消 token，归档取消不留半成品；流水线取消回归。 |
| P2-5 取消与观察 | tensor/遮罩/软边循环增加取消，解码/编码/Session/总流水线 Trace 耗时；Magick/ONNX 单次原生调用仍不能任意位置中断。 |
| P2-6 元数据副本 | 发现结果保留一个条目数组并提供 Files 投影视图；UI 批项惰性适配，不复制完整 BatchItem/结果集合；跳过目录链接。 |
| P2-7 稳定性补项 | TIFF 页数用 Ping、编码字节写入传实际 token、批处理期间禁模型变更。保留 WriteThrough/Flush(true) 持久性策略；模型状态保留旁路哈希标记，不每次推理重算整个大模型哈希。 |

### 兼容性与修复

- 配置 JSON、SQLite schema、现有输出命名、严格体积上限和原子替换语义保留。无需 DDL、索引迁移、数据回填或数据库回滚 SQL；代码回退使用分支提交回退。
- 修复未锁定比例时正式缩放仍保比例的问题，正式输出与用户指定尺寸及预览一致。
- 实际安装发现：关闭清理可能同步完成，Closing 内再次 Close 导致 .NET Runtime 异常和退出码 `-532462766`。改为 Dispatcher 排队关闭并防重复请求，安装复测正常退出。
- 独立审查复现两项 P2：旧任务外层 finally 按路径释放新任务预约；单边放大/Canvas 并发内存低估。预约改为捕获实例并比较身份释放，失败回归先 RED，再相关测试 23/23 GREEN；审查者独立复跑同样通过。
- Canvas 和允许放大的单边缩放保守单 worker，普通小图保留并发；最大面积的一张图片不足以约束整批长宽比，因此不复制一套不可靠的几何估算。新增 14 个场景，RED 为 6 失败/8 通过，修复后 Application 48/48 GREEN。代价是这两类变换吞吐降低，输出语义不变。
- 最终脚本全量曾出现 19 项 UI 测试失败，栈均指向不同 STA 同时读取编译 XAML 的共享 `PackagePart` 缓存。五个真实 WPF 渲染测试类归入同一不并行集合，匹配应用的单 UI 线程使用方式；保留全部测试与断言，未改生产逻辑。失败日志：`artifacts/wpf-parallel-red.log`。
- 主工作台采用默认软件渲染，静态矢量/渐变/偏移卡片构成纵深，不引入动画循环、3D 引擎或新运行依赖；图标有 16/24/32/48/64/128/256 七个尺寸。

### 图片与内存实测

8 张网络图片（人物、商品、动物、风景各两张）及来源/许可清单保存在忽略目录。JPEG/WebP/PNG 各处理一次，共 24 次均 Completed，输出完整解码通过。记录：`artifacts/downloaded-image-check/`。

独立资源探针对基线与当前代码使用相同 1/12/24/48 MP 高熵 BMP、JPEG、8 MiB 严格目标、禁自动缩小，每种连续处理三张；每个版本独立进程，20 ms 采样私有内存。生成器只分配一行，最大测试图 144000054 字节。

| 图像 | 基线峰值工作集 MiB | 当前 MiB | 工作集下降 | 基线私有峰值 MiB | 当前 MiB | 基线均耗时 ms | 当前 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 MP | 60.7 | 61.3 | -1.0% | 36.3 | 33.2 | 298 | 310 |
| 12 MP | 258.7 | 189.8 | 26.6% | 219.1 | 146.7 | 2635 | 2796 |
| 24 MP | 325.1 | 285.6 | 12.1% | 252.2 | 207.0 | 3172 | 3061 |
| 48 MP | 568.0 | 519.9 | 8.5% | 513.7 | 422.0 | 7132 | 6264 |

- 1/12 MP 均 Completed，24/48 MP 均 Unmet，不留下超标输出；两版本结果状态、质量与最终字节数一致。
- 48 MP 当前连续三次处理后私有内存为 65.7→114.3→145.6 MiB，仍有增长；没有证明长期内存稳定回落。
- 原始 JSON：`artifacts/resource-comparison-20261126/`；测量工具及复现命令：`tools/ImageToolkit.ResourceProbe/README.md`。

安装后的主窗口显示并空闲约十秒，同机对比：

| 渲染方式 | 空闲工作集 MiB | 空闲私有内存 MiB | 启动峰值工作集 MiB | 线程数 |
| --- | ---: | ---: | ---: | ---: |
| 默认硬件渲染 | 444.1 | 383.0 | 446.1 | 49 |
| 软件渲染 | 122.6 | 63.2 | 124.4 | 28 |

软件渲染工作集下降约 72.4%、私有内存下降约 83.5%。图形驱动模块与缓存因机器而异，模块映射大小不等于实际独占内存；不将本机结果当成通用硬上限。高 DPI CPU 开销与异机兼容性尚未验收。

### 大文件与安装验收

- build/test/publish/package 调用大小门禁；`pre-commit` 检查暂存 blob，`pre-push` 检查可达历史 blob，均只读取大小元数据。新检出须配置 `git config core.hooksPath .githooks`。
- 用 64 字节文件和 32 字节测试阈值验证：暂存拒绝、已删除历史 blob 仍拒绝、正常推送通过、分支删除通过。记录：`artifacts/large-file-guard-check.json`。
- `scripts/package.ps1 -VerifyInstallation` 已实际打包、临时目录安装、检查快捷方式/卸载登记、启动主窗口/正常关闭、已安装程序输出 JPEG/WebP/PNG/TIFF/BMP 并完整解码。
- 在固定数据目录创建配置、缓存、日志、抠图模型/助手模型/知识目录的小型哨兵后，静默 `/PURGEUSERDATA` 卸载，检查安装目录、数据、快捷方式、登记及进程均无残留；外部源文件哨兵保留。
- 已有用户安装、数据或应用进程时验收脚本保护并停止，不覆盖用户环境。静默卸载省略 `/PURGEUSERDATA` 会保留数据；交互卸载默认全清理并保留删除确认。
- 最终代码的安装证据：`artifacts/installation-check-6d878fbb357a48fd83be01595f4b09f7/result.json`，Installed/Started/Processed/Uninstalled 均为 true，KeptUserData 为 false。最终空闲工作集 123.4 MiB、私有内存 64.0 MiB、启动工作集峰值 125.3 MiB、27 个线程；失败与硬件渲染对照记录保留用于追溯。

### 最终验收与限制

- 最终 `scripts/build.ps1` 成功，0 警告、0 错误；`scripts/test.ps1` 共 **827 通过、0 失败、5 跳过**。Domain 4、Application 48、Infrastructure 440（4 跳过）、App 335（1 跳过）；证据：`artifacts/final-build.log`、`artifacts/final-test.log`。
- App 项目随后独立复跑 **335 通过、0 失败、1 跳过**，确认 WPF 渲染集合修复后的结果；证据：`artifacts/wpf-serial-confirmation.log`、`artifacts/test-results/wpf-serial-confirmation_net10.0_20261126123259.trx`。
- 最终 `scripts/package.ps1 -VerifyInstallation` 成功；五格式输出完整解码通过，正常退出与彻底卸载通过。另行复查安装目录、用户数据目录、两个快捷方式、三个卸载登记位置和应用/助手进程均无残留，外部源文件哨兵仍存在。证据：`artifacts/package-verification-delivery.log` 及上方最终安装记录。
- 最终安装包 `artifacts/installer/ImageToolkitSetup.exe` 为 89055832 字节，不进入 Git；SHA256：`088283e5c6268948abc036c5dce3674e38e9ca7ab01b74dfa0fdc429b324289f`，校验文件为 `artifacts/installer/SHA256.txt`。
- 包含忽略目录的最终文件元数据扫描通过，未发现超过 314572800 字节的文件。源码按运行时与模型、队列与一致性、视觉与交付分组提交；保留 `perf/low-memory-clean-install` 功能分支，不合并 master、不创建 Release。
- 本轮临时基线源码及重复构建目录的递归删除被自动审批拒绝（仅返回 `blocked by policy`），已保留在忽略的 `tmp/`、`artifacts/`；不进入提交或推送。未通过其他工具绕过拒绝。
- 生产 BiRefNet ONNX（932150975 字节）及真实 GGUF 未加载、未下载、未提交；不得把合成遮罩测试当成真实 AI 质量/内存验收。
- 未执行十万实体文件目录、长期大批处理、低内存异机、所有 DPI/Windows 版本的完整矩阵；普通单元测试或本机安装通过不代表整版正式发布验收。
