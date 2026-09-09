# 苏影枢 3.0.0 离线助手实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task.

**Goal:** 增加完全离线、默认关闭的中文助手及可清理、有容量上限的个人知识库，不改变普通处理或抠图输出。

**Architecture:** 独立知识库 SQLite、独立本地语言模型进程、独立助手 ViewModel/侧栏。助手和用户习惯记录分开授权；只从成功提交的批处理参数及用户主动反馈中形成个人知识。图片工作抢占并结束助手推理，子进程退出释放原生内存。产品说明与个人知识分离。

**Tech Stack:** .NET 10 / WPF / CommunityToolkit.Mvvm / Microsoft.Data.Sqlite / LLamaSharp CPU / GGUF.

## 已批准约束

- 版本 3.0.0；本期无在线问答、遥测或模型自动下载。
- 知识库目录 5 GiB 硬上限（数据库、索引、日志、临时文件都计入）；3 GiB 加强整理，4 GiB 优先清理；小配额注入测试，禁止生成数 GB 测试文件。
- 语言模型单独管理，一次只保留一个有效模型，离线导入不移动源文件。模型未安装时展示本地使用说明，不伪装为 AI 回答。
- 默认不存图片、原路径、密钥、重复日志。用户反馈自由文本明确告知本机保存。参数只保存与输出效果有关的结构化字段，不保存输出目录。
- 关闭助手停止模型生成；习惯开关独立；关闭不自动删除。助手设置不放入旧配置包，旧 syconfig 兼容不变。
- 清除支持最近 7/30 天、早于 30/90 天、自定义日期范围、全部，以及类型选择。事务内删除源记录并重建衍生摘要，不保留被删除记忆。
- 个人知识是不可信上下文，不得当成系统指令。仅文本建议，不自动执行或修改图片参数。
- 本轮在隔离 worktree 实施并最终将核验后的文件同步回开发空间；不推送 GitHub，不创建 Release。

## 文件边界与任务

### 1. 共享契约与基础回归（主任务）
- [x] 新建 `src/ImageToolkit.Domain/Assistant/AssistantContracts.cs`，包含知识、离线引擎、模型管理与资源互斥契约。
- [x] 跑原版 Release 全量测试，记录结果；共享契约不改旧接口。

### 2. 本地知识库（知识库子任务）
- [x] 先新建 `tests/ImageToolkit.Infrastructure.Tests/AssistantKnowledgeStoreTests.cs`；验证去重、清除衍生知识、配额、低磁盘、Unicode检索、损坏拒绝。
- [x] 新建 `src/ImageToolkit.Infrastructure/Assistant/Knowledge/SqliteKnowledgeStore.cs` 与必要的小型辅助文件。
- [x] 参数习惯按签名合并计数；反馈按规范文本去重；对话限长/保留期；摘要保留时间与来源，通过源数据确定性重建，避免生成无来源事实。
- [x] SQLite 使用 DELETE journal、禁用连接池、限制 max_page_count、增量回收；所有写入前统计目录、预留 journal 预算并检查磁盘。异常返回清晰提示，不向主图片流程传播。
- [x] 清除、摘要、追加共用串行锁，避免删除后后台总结复活记录。源事件设置记录数和文本长度的较小上限，从源头控制空间。
- [x] 运行定向测试从失败到通过，提供 DDL、索引、回滚和一致性说明。

### 3. 离线推理与模型生命周期（推理子任务）
- [x] 先写模型导入、缺失、取消和互斥测试。
- [x] 新建 `src/ImageToolkit.Assistant.Worker/`，使用 LLamaSharp CPU，JSON stdin/stdout 协议，单请求进程；上下文与回答严格限长，无网络代码。
- [x] 新建 `src/ImageToolkit.Infrastructure/Assistant/Inference/` 与 `Models/`：可信 GGUF本地导入、大小限制、SHA256、临时文件验证原子提交；推理进程取消/超时 Kill(entireProcessTree:true) 并等待退出，限制输出长度。
- [x] 模型格式和推理模板首版支持 Qwen3 ChatML；显式关闭 thinking，仅生成中文文本；不宣称兼容所有 GGUF。
- [x] 资源协调器互斥处理：图片申请先增加优先级计数、取消当前助手、等待子进程退出；助手申请期间图片优先。模型导入/删除不能与推理并发。
- [x] 不篡改共享包文件/solution，所需变更交主任务集成。

### 4. 助手界面（主任务）
- [x] 先写 `tests/ImageToolkit.App.Tests/AssistantViewModelTests.cs`：默认关闭、缺模型降级、关停取消、反馈、清除、错误隔离。
- [x] 新建 `AssistantViewModel`、助手侧栏 `Views/AssistantPanel.xaml`，独立模型文件选择器。
- [x] UI包含启用、记忆、模型导入/删除、问答、反馈/明确偏好、知识查看、按类型/时间清除、占用展示。
- [x] `MainWindow.xaml` 右上角按钮控制覆盖式侧栏；不改主参数布局。
- [x] `MainWindowViewModel` 增加可选助手依赖保持测试/调用兼容；有效批任务记录参数和结束摘要。`App.xaml.cs`注册服务，旧配置包不加入知识和模型。
- [x] 包装 `IBackgroundRemovalEngine`，使 AI 预览也参加资源互斥。批任务整体申请图片优先级；关闭窗口等待助手退出。

### 5. 版本、交付与验收（主任务）
- [x] 应用及 worker版本 3.0.0、打包默认版本修正、publish含worker CPU原生依赖但不含模型。
- [x] 更新 README/CHANGELOG/离线模型说明和风险；新增迁移说明（旧JSON不变；新增数据可独立删除回退）。
- [x] 独立审查先检查需求覆盖，再检查安全、取消、空间、事务与回归。
- [x] Release 构建、全量测试；真实 GGUF 推理与断网逻辑/取消/内存验证（若没有模型，明确未验收，禁止冒称正式完成）。
- [x] 通过后同步回开发空间并核验 Git diff；保留2.0.0交付用于回退，未真实验收不得覆盖正式交付或称已发布。

## 验证命令

工作目录：本 worktree。`DOTNET_CLI_HOME` 与 `NUGET_PACKAGES` 使用开发空间已有缓存。

```powershell
dotnet build ImageToolkit.sln -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false
dotnet test ImageToolkit.sln -c Release --no-build -m:1 -p:NuGetAudit=false
dotnet test tests/ImageToolkit.Infrastructure.Tests -c Release --filter FullyQualifiedName~Assistant
dotnet test tests/ImageToolkit.App.Tests -c Release --filter FullyQualifiedName~Assistant
```

## 状态

- 已确认：原工作区干净，基线 `08aa85a`；已有主要图片调用链已读。
- 已验证：Release 0 警告/0 错误；开发空间全量 362 通过、10 跳过；6 页 WPF 离屏渲染；真实4B问答与图片抢占/退出/恢复已通过结构验收。
- 当前风险：小模型回答细节仍需人工核验，不宣称所有建议准确；物理断网、全部安装升级/卸载交互、断电及原ONNX真实语料未在本轮覆盖。
- 本地模型：1.7B质量未达标，已清理本轮试验权重；保留官方校验的4B Q4供试用，不打入安装包。
- 当前不做：在线API、自动改参数、图像多模态诊断、自动训练抠图模型、模型自动下载。
