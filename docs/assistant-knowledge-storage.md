# 苏影枢 3.0.0：完全离线个人知识库存储

日期：2026-09-08。实现边界仅为 `IKnowledgeStore`，不接入网络，不调用语言模型，不存图片，不修改旧配置包或图片处理流程。

**3.0.0 当前仅为本地开发版本，尚未正式发布。** 本文记载存储实现与此前分阶段验证，不代表所有助手回答质量、真实断网、完整安装包或发布验收已完成。本轮仅完善文档，最新测试与发布由主任务负责。

## 1. 接入与兼容性

命名空间：`ImageToolkit.Infrastructure.Assistant.Knowledge`。

```csharp
public SqliteKnowledgeStore(
    string directory,
    long quotaBytes = 5L * 1024 * 1024 * 1024,
    Func<string, long>? availableDiskBytes = null,
    Func<DateTimeOffset>? clock = null);
```

- `directory`：专用本地普通目录；主应用使用 `%LOCALAPPDATA%\ImageToolkit\assistant\knowledge`，内部文件为 `knowledge.db`。构造时不建库，首次有效追加时初始化。
- `quotaBytes`：测试可注入小配额，必须大于零且不超过 5 GiB；过小配额会在写前友好失败。
- `availableDiskBytes`：输入规范化后的目录绝对路径，返回该卷可用字节；生产默认读取 `DriveInfo.AvailableFreeSpace`，测试可返回零或可控数值。
- `clock`：默认 UTC 当前时间；持久化使用 `DateTimeOffset.UtcTicks`，返回时间统一 UTC。用户自定义日期范围应由 UI 按本地时区构造 `DateTimeOffset` 后传入。
- 实际依赖为 **Microsoft.Data.Sqlite 10.0.11（MIT）**，关联 **SQLitePCLRaw 2.1.12（本地 nuspec 声明 Apache-2.0）**。包引用由主任务维护，许可原文与来源见 `docs/licenses/ASSISTANT-DEPENDENCIES.md`；本轮不改项目、包配置或共享契约。
- 仅新增实现，`IKnowledgeStore` 不变。建议按知识库目录注册单例；同进程同规范路径的多个实例也共享串行锁。
- 主应用在数据根目录 `%LOCALAPPDATA%\ImageToolkit\.instance.lock` 持有 `FileShare.None` 实例文件锁，禁止第二个应用进程使用同一数据目录，详见第 6 节。
- 助手与“记住使用习惯”默认分别关闭，独立授权；关闭自动记忆停止习惯/对话采集，关闭助手停止生成但不自动关闭独立记忆。主动保存反馈/明确偏好仍可落库，关闭开关不删除已有知识。
- 助手设置独立于旧 `.syconfig`；知识只用于提供有限上下文和确定性摘要，**不训练、不微调、不修改 Qwen3 或其他模型权重**。

```csharp
IKnowledgeStore store = new SqliteKnowledgeStore(knowledgeDirectory);
try
{
    // 参数事件在上游已完成脱敏：不要传图片、原路径、密钥或输出目录。
    await store.RecordAsync(KnowledgeKind.Habit, "格式=WebP 质量=90", cancellationToken);
}
catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
{
    // 正常取消。
}
catch (KnowledgeStorageException ex)
{
    // 上层仅显示本地知识库提示，不能令图片处理任务失败。
    // 日志只记异常分类，不记录用户反馈/偏好全文。
    ShowAssistantNotice(ex.Message);
}
```

## 2. 数据规则与确定性摘要

四类来源分别保留：Habit=0、Feedback=1、Preference=2、Conversation=3。

1. 写入前拒绝超过 **4096 个 UTF-16 code units 或 8192 个 UTF-8 字节**的单条内容；同时拒绝空白、无效 Unicode 和非法类型。检查的是原始输入，不靠去掉空白绕过限长，不截断。
2. 规范化只做 NFC、首尾空白移除、连续空白合并为一个空格。不做大小写折叠、NFKC、模糊聚类或语义改写；同一类型下规范文本相同才合并。
3. 文本表只存一份规范文本；**每次有效记录另插一条源事件并保留原始事件时刻**。即使两次发生于同一 tick，也保留两条源事件。
4. Count、FirstSeen、LastSeen 来自源事件的 `COUNT / MIN / MAX`。读取直接产生“习惯（记录 N 次）：原文”“用户反馈（记录 N 次）：原文”等确定性规则摘要；没有后台生成摘要、没有独立摘要缓存，不虚构反馈归因或图片效果事实，不进行任何模型训练。
5. ID 为文本行的自增 ID 字符串。同一存续文本的 ID 不变；文本全部清除后再次主动记录会产生新 ID，不把新记录误当作旧记忆。
6. `ReadAsync` 按 LastSeen 倒序；query 为规范化后的字面子串，使用 ordinal ignore-case 匹配。中文、emoji、组合字符可检索；`%`、`_`、引号不会被解释成 SQL 通配符或语句。limit≤0 返回空，最大返回 5000 条。
7. 对话保留 30 天：读取时只聚合仍在保留期内的对话事件，避免未整理时返回过期对话；追加/显式整理时删除过期源事件。其余类型没有静默的时间过期规则。
8. 最多 **50000 条事件、5000 份不同文本、2000 条对话事件**。重复记录也占用事件名额。达到总数量上限时一次最多淘汰 512 条非明确偏好事件；若仍无法容纳则失败，事务回滚。对话单独超限时淘汰最旧对话事件。明确偏好只能由用户主动删除。

正常文本+索引规模在数十至数百 MiB以内，而非用满 5 GiB；该范围不是文件大小预测。用户自由文本属于不可信上下文，上层不能将其中内容解释成系统指令或自动执行参数修改。

## 3. DDL 与索引

数据库结构版本 `PRAGMA user_version=1`：

```sql
CREATE TABLE knowledge_texts(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 3),
    normalized TEXT NOT NULL
      CHECK(length(normalized) BETWEEN 1 AND 4096
        AND length(CAST(normalized AS BLOB)) <= 8192),
    UNIQUE(kind, normalized)
);

CREATE TABLE knowledge_events(
    id INTEGER PRIMARY KEY,
    text_id INTEGER NOT NULL
      REFERENCES knowledge_texts(id) ON DELETE CASCADE,
    occurred_utc_ticks INTEGER NOT NULL
);

CREATE INDEX ix_knowledge_events_text_time
    ON knowledge_events(text_id, occurred_utc_ticks);
CREATE INDEX ix_knowledge_events_time
    ON knowledge_events(occurred_utc_ticks);

CREATE VIEW knowledge_summary AS
SELECT t.id, t.kind, t.normalized,
       count(*) AS event_count,
       min(e.occurred_utc_ticks) AS first_seen,
       max(e.occurred_utc_ticks) AS last_seen
FROM knowledge_texts t
JOIN knowledge_events e ON e.text_id=t.id
GROUP BY t.id;

PRAGMA user_version=1;
```

索引理由：

- 唯一索引 `(kind, normalized)`：准确去重及不同类型隔离；文本上限防止索引键无限增长。
- `(text_id, occurred_utc_ticks)`：文本源事件聚合、外键清理、孤儿文本检查。
- `(occurred_utc_ticks)`：跨类型时间范围删除。
- 不建 FTS 表或额外摘要物化表，避免副本占用与删除遗漏；最多 5000 份文本下，确定性聚合后做内存字面检索。
- 后续扩展索引需同时评估 journal、目录配额与删除一致性，不能只看查询速度。

读取对 Conversation 额外按 `occurred_utc_ticks >= clock.UtcTicks - 30天` 过滤后聚合；视图本身展示当前持久化的全部源事件统计。`KnowledgeUsage.EntryCount` 为持久化文本数，尚未物理整理的过期对话可能仍被计入。

## 4. 时间删除与事务边界

`KnowledgeDeleteFilter` 使用 `[FromInclusive, ToExclusive)`；null 代表无此边界或全部类型。双端范围必须起始早于结束。支持 UI 映射最近 7/30 天、早于 30/90 天、自定义日期与全部。

应用执行的核心删除 SQL：

```sql
BEGIN IMMEDIATE;
DELETE FROM knowledge_events
WHERE (:from IS NULL OR occurred_utc_ticks >= :from)
  AND (:to IS NULL OR occurred_utc_ticks < :to)
  AND (:kind IS NULL OR text_id IN
      (SELECT id FROM knowledge_texts WHERE kind=:kind));

DELETE FROM knowledge_texts
WHERE NOT EXISTS (
    SELECT 1 FROM knowledge_events WHERE text_id=knowledge_texts.id
);
COMMIT;
```

- 实际实现通过 `SqliteTransaction` 执行，值全部参数化。
- 视图没有自己的持久化状态：事务提交后读到的摘要完全由剩余事件决定，没有“已删除源但旧摘要仍在”的窗口。
- 同进程追加、读取、清除和整理均经过固定条带 `SemaphoreSlim`；相同目录跨实例串行，不采用无限增长的静态锁字典。
- SQLite 同步 IO 通过 `Task.Run` 离开 UI 线程。排队、写前、事务提交前检查 CancellationToken；取消或异常时 dispose 未提交事务，回滚源和文本。
- **提交是取消语义的分界点**：提交后的请求不能再被承诺回滚；清除提交后的增量回收不因后续取消而恢复旧数据。没有脱离任务的后台摘要/回写工作。
- 空间不足的写前整理可能先独立提交有限淘汰，再尝试追加；后续追加被取消或失败时，这次已经提交的空间整理不会被撤销，但不可能重新引入已删除源事件。明确偏好不受这种整理影响。
- 初始建库事务回滚留下的空 SQLite 文件可以重试初始化：仅限 user_version=0 且 sqlite_schema 完全为空，不删除文件；未知版本或已有未知结构拒绝覆盖。

## 5. 配额、磁盘与回收

### 配置

| 项目 | 实现 |
|---|---|
| 整个知识目录硬配额 | 默认 5 GiB，包括数据库、索引、journal、子目录内其他文件；不含独立模型目录 |
| 整理阈值 | 配额 60%（默认 3 GiB），一次最多清理 512 条非明确偏好 |
| 加强阈值 | 配额 80%（默认 4 GiB），一次最多清理 2048 条非明确偏好 |
| 清理顺序 | 过期对话；其他对话；按源事件时间最旧的 Habit/Feedback |
| journal | DELETE；拒绝异常 WAL/SHM，不自动切换或删除未知侧文件 |
| connection | Pooling=false，Cache=Private，锁等待 2 秒 |
| SQLite | page_size=4096、auto_vacuum=INCREMENTAL、synchronous=FULL、foreign_keys=ON |
| 临时数据 | temp_store=MEMORY，cache_size=-2048；不生成磁盘排序/FTS 临时副本 |
| 删除 | secure_delete=ON；提交后 drain `PRAGMA incremental_vacuum` 结果回收页 |
| 禁止 | 全量 VACUUM、宽泛递归删除、损坏后自动重建/删除、删除非本实现文件 |

Qwen3 GGUF 通过用户确认下载或手动本地导入，在独立 CPU worker 中推理；模型位于 `%LOCALAPPDATA%\ImageToolkit\assistant-models`，空间另算，不包含在知识库 5 GiB 内，也不随安装包分发。模型来源与许可证见 `docs/licenses/ASSISTANT-MODELS.md`：主任务确认 Qwen3-1.7B-Q8_0 运行通过但建议存在错误、质量未达标；Qwen3-4B-Q4_K_M 已完成本机问答与进程生命周期验证，但回答质量仍需人工确认。两者均不因本记录而列为推荐模型，不能把下载或运行通过等同于质量通过。

### 写前预算

设 D 为当前数据库大小，U 为整个目录文件总字节：

```text
journal 保守预算 = 2 × D + 64 KiB
单次增长预算    = 128 KiB
追加要求        = U + journal 保守预算 + 单次增长预算 <= quotaBytes
删除/整理要求   = U + journal 保守预算 <= quotaBytes
磁盘额外底线    = max(1 MiB, min(64 MiB, quotaBytes / 16))
可用磁盘要求    = journal预算 + 增长预算 + 磁盘额外底线
```

每个写路径都预检；可能触发恢复的既有 journal 在打开数据库前也预检。`max_page_count` 每次写设置为“当前页数+32页”与“扣除目录其他文件及64KiB后约三分之一配额页数”的较小值。该限制刻意为 journal 保留空间，**不是允许数据库文件单独用满 5 GiB**。

预算不足时先尝试有限清理并增量回收，再检查追加预算。若连清理事务的 journal 都无法安全容纳（例如别的程序塞满该目录或整卷磁盘不足），不能冒险整理，直接抛出友好的 `KnowledgeStorageException`，保留所有文件。达到事件/文本上限也会清理非明确偏好，清理不足则友好失败。

全部清除不删数据库文件：删除事件和孤儿文本后增量回收，留下小型合法数据库和 schema。逻辑删除成功但空间回收受锁/磁盘限制时，可释放空间后重试 `CompactAsync`；不把回收失败当成允许恢复源事件的理由。

## 6. 文件安全与错误隔离

- 主程序 `ApplicationInstanceLease.TryAcquire(dataDirectory)` 在注册存储服务前，以 `OpenOrCreate / ReadWrite / FileShare.None` 打开数据根目录的 `.instance.lock`，并在整个应用生命周期内持有句柄；若文件被已有实例占用，第二实例提示后退出。
- 应用退出或崩溃后由操作系统释放句柄；零字节锁文件可以保留，**是否存在文件不代表是否被锁定**。不要通过手动删除运行中实例的锁文件尝试多开。
- 该锁作用于整个应用数据目录（不是安装目录，也不是每次 SQLite 事务）。知识库内部 Semaphore 处理同进程调用串行；两层共同避免正常应用实例并发预算检查。直接在其他程序中调用 `SqliteKnowledgeStore` 不会自动取得应用实例锁。
- 检查知识库目录所有现存祖先、目录本身、递归计量遇到的每个文件/目录；拒绝符号链接和 Windows reparse point/junction，连悬空链接也检查。
- 计量上限 32 层、10000 个目录项，超限拒绝操作，不跟随不明目录树。
- 未知文件只计入配额，不删除。生产代码没有 `File.Delete` 或 `Directory.Delete`；侧日志生命周期交给 SQLite。
- SQLITE_CORRUPT / SQLITE_NOTADB 返回明确损坏提示，原文件不删除、不自动重建。未知 schema/version/日志模式同样拒绝覆盖。
- SQLite 其他错误、IO 和无权限错误转为 `KnowledgeStorageException`，不包含用户正文；上层必须隔离这些异常，不能中断主图片流程。
- 存储不做二次业务脱敏。输入参数由上游保证已经去掉路径、密钥、输出目录；用户自由反馈只在显式告知后传入。

## 7. 回滚与恢复

### 应用回滚

1. 关闭助手，等待当前操作及 worker 结束，退出应用并释放实例文件锁后操作数据库；不要同时运行 3.0.0 与旧版访问同一数据目录。
2. 回滚到旧版程序即可：新知识库是独立目录，不改变原 syconfig、JSON、图片和模型。
3. 若需保留知识，人工备份整个专用目录；不要仅复制正在写入的 db 而漏掉 hot journal。
4. 不自动删除知识目录；用户明确同意清除时优先用本 API。知识清除、模型删除是两个独立操作；不要递归删除整个 `%LOCALAPPDATA%\ImageToolkit`，避免误删旧配置、日志及抠图模型。

### SQL 回滚

正常业务删除在 COMMIT 前：

```sql
ROLLBACK;
```

**COMMIT 后不提供自动恢复被遗忘记忆的机制**。若用户明确要求人工恢复，只能关闭应用后恢复删除前的完整一致备份；这会重新引入已删记忆及回退备份后的新记录，必须再次征得用户同意。

若仅需在离线备份副本上撤销 v1 schema（破坏性，非应用运行时操作）：

```sql
PRAGMA foreign_keys=ON;
BEGIN IMMEDIATE;
DROP VIEW IF EXISTS knowledge_summary;
DROP TABLE IF EXISTS knowledge_events; -- 同时移除事件索引
DROP TABLE IF EXISTS knowledge_texts;  -- 同时移除唯一索引
PRAGMA user_version=0;
COMMIT;
```

不在生产库自动执行此 DDL 回滚，也不自动尝试把该副本重新作为运行库。

恢复后的检查 SQL：

```sql
PRAGMA integrity_check;   -- 期望 ok
PRAGMA foreign_key_check; -- 期望空结果
SELECT t.id FROM knowledge_texts t
WHERE NOT EXISTS (SELECT 1 FROM knowledge_events e WHERE e.text_id=t.id); -- 期望空
SELECT * FROM knowledge_summary ORDER BY last_seen DESC;
```

## 8. 风险与验收边界

- 配额按目录文件逻辑字节计量，实际文件系统分配、NTFS元数据、其他进程写入不由本实现控制；磁盘预留降低风险但不能替代 OS 配额。
- 此目录应仅归当前用户与单个应用进程使用，避免网络目录。主应用已实现上述实例文件锁；不取得该锁的外部程序、旧版本或直接存储调用不受其约束。SQLite 事务和同进程 Semaphore 不能替代多个任意进程之间的统一目录配额管理。
- 路径检查会拒绝静态 reparse point，但无法消除有同等目录写权限的恶意进程在检查后替换路径的 TOCTOU；专用目录需有合适 ACL，不应让不可信程序写入。
- `secure_delete` 和页回收验证的是当前数据库逻辑文件，不承诺抹除 SSD历史块、卷影副本、系统备份或外部副本。无需保留的备份应由用户自行管理。
- 对话源事件在下次追加/Compact时物理过期；Read立即隐藏过期部分，但纯闲置目录不会自行启动定时器删除文件。
- 清理删除、取消及事务测试覆盖进程内路径，不替代断电/真实磁盘写满/多进程恶意竞争故障注入验收。
- 低磁盘可能暂时阻止清除，因为删除同样需要回滚日志；必须先释放本卷空间，禁止为了“强制清空”直接递归删除目录。

## 9. 测试记录与命令

以下为此前知识库实现阶段的验证记录，不是本轮文档修改后的重新运行结果，也不是 3.0.0 全项目发布验收结论。

TDD：初始测试在空实现上 **17 失败、0 通过**；随后通过。追加边界测试发现并修复：

- 过期对话在未整理时的 Count/First/Last 过滤；
- 既有 journal 打开前的磁盘预算；
- 初始建库事务回滚留下空库后不能重试。

最终定向 **34 通过、0 失败、0 跳过**。覆盖四类规范去重、源事件时间范围删除重建、类型隔离、UTF-8/SQL字面检索、超长拒绝、目录配额、低磁盘、3/4 GiB比例阈值、明确偏好保护、事件/文本/对话数量上限、取消事务/排队、跨实例并发、清除后页回收与内容不残留、SQLite损坏/未知版本保留、空库重试、Windows根/嵌套junction拒绝。

在指定 worktree 内运行：

```powershell
$env:DOTNET_CLI_HOME='D:\专用工具\图批处理\开发空间\.dotnet-home'
$env:NUGET_PACKAGES='D:\专用工具\图批处理\开发空间\.nuget\packages'
& 'C:\Program Files\dotnet\dotnet.exe' test `
  tests/ImageToolkit.Infrastructure.Tests/ImageToolkit.Infrastructure.Tests.csproj `
  -c Release --filter FullyQualifiedName~AssistantKnowledgeStoreTests `
  -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false
```

早期共享 worktree 中其他子任务尚未完成时，曾通过命令行 `DefaultItemExcludes` 临时排除未实现的其他助手测试以获得知识库红灯；没有改项目配置。最终上述标准命令不需要排除任何测试源码。

Infrastructure 全项目回归：沙箱内 177 通过、2 个其他模块的 `File.Replace` 访问拒绝、9 跳过。取得权限后单独复核该两项均通过；随后沙箱外完整重跑 **179 通过、0 失败、9 跳过（188 项，53秒）**：

```powershell
& 'C:\Program Files\dotnet\dotnet.exe' test `
  tests/ImageToolkit.Infrastructure.Tests/ImageToolkit.Infrastructure.Tests.csproj `
  -c Release --no-build -m:1 -p:NuGetAudit=false
```

9 项跳过来自真实图像/模型验收条件，不能据此宣称已完成真实 AI 模型验收。5 个本子任务文件逐个 `git diff --no-index --check` 无空白错误（仅工作区 LF/CRLF 提示）。
