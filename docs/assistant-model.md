# 苏影枢 3.2.0：离线语言模型与知识协同

## 3.1 问答参考

每次提问从本地有界记录中按主题与关键词选取最多 6 条个人知识，结合内置软件手册、脱敏参数交给现有本地模型。明确偏好优先，相关反馈与习惯补充；历史 AI 对话不作为可靠事实再次检索。

回答下方可展开查看最终提供给模型的参考快照。这不是“模型实际采用了全部参考”的证明。没有相关知识时仍可使用模型自身能力；知识库读取失败会明确标注并降级，不泄露异常路径。未安装语言模型时只显示本地说明和设置引导。

检索不使用额外嵌入模型，不训练权重。主题/关键词匹配存在遗漏或误匹配，模型建议也可能出错；用户应人工核对。知识库结构、配额、清理机制和模型下载控制不变。

## 3.1 回答护栏

- 从最多 5000 条本地记录中的明确偏好构造候选规则，不把习惯或反馈升级为硬限制；首次使用需确认。冲突不自动按时间覆盖，条件不明先澄清。
- 目标清晰度、可放宽体积和禁止覆盖分开；当前 500 K 是现状，不是推荐值。本次临时要求只改变当前建议依据，不改长期记录。
- Worker 仅对受信前缀请求启用 JSON grammar。六字段为 analysis（十种原因代码）、compression、output、format、certainty、references。
- 已确认规则写入紧随前缀的固定协议头；Worker 只读取这一有界头部，并收窄可生成选项：固定上限不能生成 relax，禁止覆盖不能生成 overwrite。引用数据中的伪造头部无效，主程序仍独立校验。
- 模型基于知识与参数选择可能原因及建议方向，程序验证枚举、规则冲突和实际引用 ID，再生成中文说明；不直接展示模型自由文本。这样不能通过换一种说法绕过覆盖、数字或保证成功检查。
- 引用编号验证不是引用语义证明；可能原因不是确定诊断。安全模式不提供任意长文生成，覆盖范围外优先澄清。
- 无效草稿最多修正一次，使用同一不可变参考快照；再失败显示“本地规则说明（不是AI回答）”。引擎异常、超时或取消不重试。
- 知识库读取失败时暂停模型建议，而非把限制视为空。规则确认缓存仅在内存，保存偏好、清理、关闭或退出即失效。
- 图片优先令牌及规则版本在推理后、发布前和记忆写入前核对，防止清理后复活或发布旧偏好建议。

## 支持范围

- 完全本机 CPU 推理；无联网问答、遥测或远程执行。仅用户在设置页主动确认的模型下载访问官方 HTTPS 来源，下载服务与推理隔离；安装包不附带权重。
- 首版采用 **Qwen3 GGUF / CPU**，不是“支持所有 GGUF”。仅接受 GGUF v3、`general.architecture=qwen3`（非 MoE）；同架构其他量化可导入，但不承诺实际推理兼容性。
- 1.7B Q8 运行通过但回答质量未达标，不作为推荐；后续用 **Qwen3-4B-Q4_K_M.gguf** 复验。固定来源、许可、大小与 SHA256 见 `docs/licenses/ASSISTANT-MODELS.md`，最终运行与回答核验见 `docs/releases/v3.0.0-test-report.md`。模型许可为 Apache-2.0，权重不随包分发。
- 请只从可信官方来源取得权重并核对来源哈希。导入时计算的 SHA256 用于发现后续损坏，不是来源签名，不能证明任意第三方文件安全。
- 单模型默认上限 8 GiB，与知识库 5 GiB 配额分开。替换期间需要同时容纳旧模型与新模型；磁盘写入失败时旧模型不变。
- 无模型时返回明确的模型下载/本地导入说明；不能将普通帮助文字标为 AI 生成。
- 参数建议优先使用界面 M/K 单位；对可识别的显式 M/K→B 换算增加确定性校验，错误时隐藏模型回答并显示标明来源的本地说明。此校验只覆盖该类数值断言，不是通用语义正确性保证。

## Public API / DI

命名空间：

```csharp
using ImageToolkit.Domain.Assistant;
using ImageToolkit.Infrastructure.Assistant.Inference;
using ImageToolkit.Infrastructure.Assistant.Models;
```

实例构造（应用生命周期内各保留一个实例）：

```csharp
var models = new AssistantModelManager(modelDirectory);
// 单元测试可注入较小上限：new AssistantModelManager(modelDirectory, maximumModelBytes: 1024);
var resources = new AssistantResourceCoordinator();
var engine = new OfflineAssistantEngine(models, timeout: TimeSpan.FromMinutes(3));

// 分别注册为 IAssistantModelManager / IAssistantResourceCoordinator / IOfflineAssistantEngine。
var answer = await resources.RunAssistantAsync(
    ct => engine.GenerateAsync(prompt, ct), lifetimeToken);

await resources.RunAssistantAsync(async ct =>
{
    await models.ImportAsync(selectedGgufPath, progress, ct);
    return true;
}, lifetimeToken);

await resources.RunAssistantAsync(async ct =>
{
    await models.RemoveAsync(ct);
    return true;
}, lifetimeToken);

using (await resources.AcquireImagePriorityAsync(imageCancellationToken))
{
    await RunImageWorkAsync(imageCancellationToken);
}

// 先取消 UI 生命周期 token，阻止已排队请求；再等待当前动作完成清理。
await resources.CancelAssistantAsync(CancellationToken.None);
```

额外 API：

- `IResumableAssistantModelDownloader`：`GetPendingAsync` 只读取本地断点；`PauseAsync` 停止并保留；`DiscardAsync` 停止并清理。普通取消令牌及退出保留有效断点，只有显式丢弃、完整成功或拒绝不可信数据时清理。`DownloadAsync` 由用户明确确认后调用，自动选择新建或续传。
- 生产下载器注入同一个 `IAssistantResourceCoordinator`，只对最终导入申请租约；调用方不得再把整个下载包在资源租约里，以免嵌套等待或阻碍图片任务。
- `Task<string> AssistantModelManager.GetModelPathAsync(CancellationToken)`：校验清单、大小、架构及完整 SHA256 后返回已安装文件路径。每次完整校验会读取整个文件，不应在高频 UI 轮询中调用；`GetStatusAsync` 同样进行完整校验。
- `OfflineAssistantEngine(Func<CancellationToken, Task<string>> modelPath, IAssistantWorkerProcessFactory processFactory, TimeSpan? timeout = null)`：用于进程边界测试。生产构造函数不接受任意 worker 路径。
- `IAssistantWorkerProcess` 抽象 stdin/stdout/stderr、`KillTree()`、`WaitForExitAsync()`、退出码与释放。
- `AssistantPromptPolicy`、`GgufModelValidator` 是无原生依赖的纯逻辑；worker 工程通过源码链接共享它们，不引用 Infrastructure 程序集。
- `LocalModelDriveGuard.EnsureLocalDrive(path, driveTypeProvider)`：访问文件前检查驱动器根的 `DriveType`，拒绝 `Network`，worker 同样使用此检查。测试可注入类型查询，无需真实 SMB 连接。
- 原两参数 `AssistantModelManager` 构造保持兼容；新增三参数重载 `(string modelDirectory, long maximumModelBytes, Func<string, DriveType> driveTypeProvider)` 用于测试。构造仅标准化路径字符串，不查询驱动器或拒绝网络目录；状态、导入、删除、取模型路径时再校验，避免助手关闭时不安全的 AppData 目录阻断主程序启动。

**锁边界**：引擎不获取资源协调器。模型管理只使用自身操作串行锁，不重复获取协调器。UI 须将生成、导入、删除放到同一个协调器中执行，避免嵌套 `RunAssistantAsync` 死锁。资源互斥仅保证本应用单实例内的行为，不提供跨程序实例的目录锁。

## 进程协议与禁 thinking

只启动：

```text
AppContext.BaseDirectory/assistant-worker/ImageToolkit.Assistant.Worker.exe
```

- 无 shell、无命令行参数、无临时明文 prompt 文件、无可配置 exe 路径。
- UTF-8 stdin 一个 JSON，请求写完后关闭 stdin；stdout 一个 JSON，进程退出。不使用 JSONL 流式 token 返回。
- stdin JSON 最多 64 Ki 字符，问题最多 8000 字符；上下文 4096 tokens，回答最多 512 tokens、8192 字符。token 总量含固定系统提示及输出预留；过长问题明确要求缩短，不静默截断知识。
- stdout 最多 64 Ki 字符；stderr 用 2048 字符固定缓冲持续丢弃，不累积日志，不传给用户。worker 禁用 llama 原生日志回调，异常只返回固定错误码。

```json
{"ModelPath":"D:\\本机模型\\model-<guid>.gguf","Prompt":"如何调整输出大小？","MaxTokens":512}
```

```json
{"Answer":"中文建议","ErrorCode":null}
```

错误 `ErrorCode` 为 `invalid_request`、`context_limit`、`output_limit`、`cancelled` 或 `inference_failed`；宿主只映射固定中文提示，绝不直接显示错误码或进程日志。

已通过本地 NuGet **LLamaSharp / LLamaSharp.Backend.Cpu 0.27.0** 包的 `lib/net8.0/LLamaSharp.xml` 和 Release 编译核验：

- `ModelParams`、`LLamaWeights.LoadFromFileAsync`、`StatelessExecutor.InferAsync`。
- `StatelessExecutor.ApplyTemplate/SystemMessage` 存在，但该入口没有 `enable_thinking` 参数。本实现使用 `ApplyTemplate=false`，固定 ChatML 系统/用户角色，并用 `/no_think` 和预填充空的闭合 `<think>` 块禁用 thinking，不运行文件自带的任意模板。
- `DefaultSamplingPipeline`：Temperature=0.7、TopP=0.8、TopK=20、MinP=0、PresencePenalty=1.5；`GpuLayerCount=0`，最多 8 个 CPU 线程。
- 输出再次去除 thinking 和 ChatML 控制标记，未闭合 thinking 拒绝返回。语义上的提示注入无法靠转义完全解决，因此助手只给文本建议，不接入工具、不执行或修改图片参数。

宿主默认总超时 3 分钟（包含完整模型校验），可配置至 1 小时；worker 自身最多 10 分钟。取消或超时调用 `Kill(entireProcessTree:true)` 并以不可取消等待确认退出，之后 `GenerateAsync` 才结束。一请求一进程，使原生模型内存随退出释放，不依赖 GC。

如果系统拒绝 Kill，仍等待实际退出而不是提前放行图片；此时等待可能延长。worker 自身期限是辅助保护，不保证能中断卡死的原生调用。主机异常崩溃、断电不属于正常取消路径，仍需真实环境验证。

## 模型文件的一致性

调用方提供专用本机目录，禁止 UNC/设备路径、映射网络盘（例如 `Z:\` 对应 SMB）、备用数据流、符号链接和重解析点；只接受 `.gguf`，拒绝 exe/脚本，即使它们具有伪造的文件头。驱动器类型在各次操作访问文件属性/内容前重新检查，不缓存构造时类型；本机固定盘和可移动盘行为不变。

导入步骤：

1. 以只读共享方式打开源文件，检查大小、GGUF magic/version 和架构元数据；元数据解析有总字节、元素数、字符串长度及取消限制。
2. 同目录写入 `model-<guid>.gguf.tmp`，流式复制并计算 SHA256，不移动源文件；刷新磁盘并复验候选元数据。
3. 写入并刷新 `manifest-<guid>.tmp`，保存权重文件名、大小、SHA256、架构、清单版本。
4. 最后检查取消，将候选改名为 `.gguf`；用同目录 `File.Replace`（首次为 `File.Move`）原子切换 `active-model.json`。**这个提交点之后不再响应取消并回滚**，避免已成功替换却向 UI 报失败。
5. 删除旧的、仅由管理器生成的权重文件；失败或取消清除当前候选和临时文件。清单始终只引用一个有效模型。

删除先移除清单，再删除管理器自己的权重，不递归删除调用方目录，不删除外部源文件。旧文件被外部程序锁定时可能留下不活动孤儿文件，后续成功导入或删除会再次尝试清理；不能据此承诺立即回收全部磁盘空间。断电可能留下未引用候选或 `.tmp`，它们不会被用作有效模型。清理残留文件前应退出应用并确认它们不被 `active-model.json` 引用。

GGUF 元数据检查不代替原生权重加载验证，也不是恶意模型沙箱。不要把未经真实推理验证的文件宣称为兼容模型。

回退：保持源 GGUF 不变，退出程序后移除独立模型目录即可；旧图片配置、旧 syconfig、知识库表结构均无变更。替换成功后仅保留新模型，没有自动保留旧权重供版本回滚，需要重新导入旧源文件。无 SQL/Redis/MQ 变更。

## 3.0.0 反馈修订：显式模型下载

0909 界面将“一键下载推荐模型”置于助手设置首屏。各项圆形 `?` 点击展示固定本地说明，不调用模型、网络或知识存储；模型卡片仅显示状态摘要，完整状态仍可在模型帮助中查看。下载仍需明确确认，不因“一键”文案省略授权。版本仍为未公开的 `3.0.0`，本次增加下载控制，不做历史数据迁移。

- `IAssistantModelDownloader` 与模型管理器分离，注册及初始化不访问网络、不创建下载目录。仅用户点击“下载模型”并确认后发起请求；问答、推理、图片和个人知识不发送至下载站点。
- 固定官方 `Qwen/Qwen3-4B-GGUF`，修订 `bc640142c66e1fdd12af0bd68f40445458f3869b`，文件 `Qwen3-4B-Q4_K_M.gguf`，2,497,280,256 字节；SHA256 为 `7485FE6F11AF29433BC51CAB58009521F205840F5B4AE3A32FA7F92E8534FDF5`。无自定义 URL 或自动镜像切换。
- 仅允许 HTTPS/443 精确主机 `huggingface.co`、`cas-bridge.xethub.hf.co`、`us.aws.cdn.hf.co`，最多 5 次重定向；禁用 Cookie 和默认凭据，不显示响应正文、签名 URL 或私有路径。
- 暂存位于 `%LOCALAPPDATA%\ImageToolkit\assistant-downloads` 的受控目录，只保留当前固定模型的一个断点。128 KiB 缓冲流式读取，续传也必须验证完整长度及 SHA256，再调用既有原子导入。下载及导入前检查磁盘余量；不递归清理未知文件。
- 网络下载不持有图片/推理资源租约，仅最终导入申请图片优先级租约。下载最小化后仍可操作图片；图片处理期间导入等待，图片优先。单次运行总时限 2 小时、单次无活动时限 60 秒。失败或提交前取消不替换原有效模型；提交后不回滚已安装模型。
- 暂存删除失败抛出专用 `AssistantModelDownloadCleanupException`，页面持续显示“模型可能已安装，但暂存清理未完成”，不伪报全部成功。退出应用后核验暂存目录；不可因此删除有效模型目录。
- **停止下载（暂停）**：停止网络传输，保存已下载部分，按钮变为“继续下载”。暂停文件是主动保留的下载数据，不是已安装模型或个人知识。
- **继续下载**：用户点击并确认后联网，从有效断点继续；服务端返回的范围必须与本地进度匹配，不能把完整响应直接拼接到断点后。若服务端不接受续传，则保留进度并明确提示，不擅自从零覆盖重下。最终完整哈希验证通过才允许导入。
- **取消下载**：终止当前下载并等待文件关闭，清理受控下载文件及续传记录。只有清理成功才显示“已清理”；失败保留重试入口，不删除已安装模型、抠图模型或知识库。
- **下载最小化**：收起侧栏，下载继续。主界面保留可点击的进度入口，展开后定位到模型设置。下载中侧栏右上角的按钮显示“下载最小化”，Esc 或 AI 入口收起面板也不会取消下载。
- **退出软件**：按暂停处理并等待收尾。重启后仅查询本地进度，显示“已暂停”，用户点击继续才联网，不会自动下载。
- 网络/CDN 不可用时仍可使用本机可信 GGUF 导入。5 GiB 是个人知识上限，不包括语言模型、下载暂存或整个应用磁盘占用。

反馈修订的测试、UI 与卸载边界见 `docs/releases/v3.0.0-polish-test-report.md`；下方子任务记录为初轮历史验收，不代表本轮重复运行真实权重全流程。

## 主任务打包规则

- Worker：`net10.0-windows` / x64，版本 3.0.0，两个 LLamaSharp 包版本由 central packages 固定 0.27.0。
- `app.manifest` 的 `activeCodePage=UTF-8` 必须随构建嵌入 **worker exe**。本机实测缺少它时，托管层能读取中文目录，但 llama.cpp 的 Windows CRT `fopen` 对相同路径报不存在。不要改为 `dotnet worker.dll` 启动，否则宿主 exe 的进程代码页可能不同；固定 exe 启动已覆盖此边界。
- Infrastructure 不需要引用 LLamaSharp 或 worker；主 App 的 worker ProjectReference 应为 `ReferenceOutputAssembly=false`。
- 开发构建：将 worker 的**完整构建输出目录**复制到 App 输出的 `assistant-worker/`，不能只复制 exe/dll。
- 发布：独立 `dotnet publish` worker，`-c Release -r win-x64 --self-contained true`，输出到主程序发布目录的 `assistant-worker/`。保留 `.deps.json`、`.runtimeconfig.json`、所有托管/CPU 原生库以及 `runtimes` 内目录结构；不要把依赖扁平复制到图片宿主根目录，不启用裁剪/单文件后省略原生依赖。
- 包内不含 GGUF，也不含测试 prompt、用户模型清单和个人知识。保留 LLamaSharp、llama.cpp 及实际依赖的许可声明。

## 验证与交接

两组定向单测覆盖复制/哈希/重启读取、单模型替换、格式和路径拒绝、取消/提交失败保留旧模型、篡改、删除、串行化、图片并发租约、取消等待、关停、stdout 限长、stderr 排空、进程 Kill/等待屏障、固定路径/JSON stdin 和禁 thinking。

```powershell
$env:DOTNET_CLI_HOME='D:\专用工具\图批处理\开发空间\.dotnet-home'
$env:NUGET_PACKAGES='D:\专用工具\图批处理\开发空间\.nuget\packages'
& 'C:\Program Files\dotnet\dotnet.exe' build src/ImageToolkit.Assistant.Worker -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false
& 'C:\Program Files\dotnet\dotnet.exe' test tests/ImageToolkit.Infrastructure.Tests -c Release --filter 'FullyQualifiedName~AssistantInferenceTests|FullyQualifiedName~AssistantModelManagerTests' -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false
```

2026-09-08 本子任务核验记录：

- Worker 正常 Release 构建 0 警告 / 0 错误；两组定向单测 **51/51 通过**（含映射盘/延迟校验的 9 项新增用例：RED 7 失败、2 通过，GREEN 全通过；测试不连接真实网络）。
- 使用主任务已下载的官方 Q8 权重和 `scripts/verify-assistant-worker.py` 实测正常 worker：生成 8.29 秒、10.62 秒；1.58 秒取消退出；取消后的新进程 3.69 秒正常生成。三次生成均 exit=0、stderr=0、无 thinking 标签，最高峰值私有内存 889.46 MiB（不等于包含内存映射权重的完整驻留占用）。
- 原始记录位于 worker 的 `obj/worker-acceptance.json`，属于本机核验产物，不打包分发。临时原生诊断代码已经移除。
- **回答质量未通过完整验收**：例如白背景问题未优先引用 PNG/JPEG 差异，并提及上下文未给出的参数；不能把生命周期通过等同于建议准确。

本子任务没有重复下载模型。交付前仍需主任务验收：真正断网生成、过长上下文、生成中图片抢占、关闭程序、worker 退出后内存下降、低磁盘导入失败、完整发布包独立运行，以及产品事实约束和回答准确性。脚本和单元测试不能代替这些验收，也不能据此宣称正式发布完成。
