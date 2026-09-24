# 离线助手易用性与故障诊断实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans. 使用测试先行与独立审查。

**Goal:** 用户已批准故障诊断、切题简短回答、可编辑偏好卡片三项，不在本轮自动发布。

**Architecture:** 保留现有 WPF/MVVM、隔离 Worker 和图片优先协调器。诊断走确定性本地检查，不交给模型猜测；偏好使用知识库事务替换，不先删后写；回答在已有严格协议校验之后按问题相关性显示，不能通过相关性过滤绕过安全校验。

**Tech Stack:** .NET 10、WPF、SQLite、xUnit，复用现有依赖。

## 已确认事实与影响边界
- 基线 d28f59d，工作区初始干净，分支 codex/offline-assistant-usability。
- 回答链 AssistantViewModel.Answers → PromptBuilder → Worker → AnswerGuard。
- 偏好链 AssistantViewModel → IKnowledgeStore → SqliteKnowledgeStore；更改必须事务原子、清理不复活、取消旧回答。
- 故障链 OnnxBackgroundRemovalEngine → MagickImageProcessor → ImageProcessingStageException → 预览/批任务。
- 不上传图片、路径、日志、知识，不自动修改参数，不调整模型，不自动发布安装包/Release。
- 原有 3.1.0 正式产物不动，暂不修改版本号；本轮为下一版待验收源码。

## 任务 A：回答相关性（主执行）
- [x] 新建 AssistantAnswerPresentationTests：压缩排除 PNG、单句回答、无关模型原因、约束冲突仍拒绝。
- [x] AssistantAnswerGuard 添加可选 question 参数；保留旧调用格式，用户问答走简洁渲染。
- [x] 新建 AssistantAnswerPresentation：仅从问题判定主题，未知主题保守澄清；程序拥有结论与最多三条步骤，不显示模型自由文字。
- [x] AssistantViewModel.Answers 传入问题；提示词说明无关建议 none。
- [x] 定向验证通过；真实模型人工复核追加背景主题回归，末轮统一验收。

## 任务 B：偏好编辑（独立执行）
- [x] 测试偏好保存/替换原子性、冲突、取消、删除、重启读取及图片处理参数不变。
- [x] 提供结构化偏好卡片和编辑保存入口；保存前预览差异、确认替换明确偏好，保留反馈/习惯/对话。
- [x] IKnowledgeStore 增加兼容的显式替换能力，SQLite 在单事务内删除旧明确偏好并写入新记录、摘要视图同步；无数据库迁移。
- [x] 新偏好使确认缓存及进行中回答失效；“本次”维度临时覆盖须确认，不永久修改。
- [x] 针对性测试先红后绿，报告文件和验证命令。

## 任务 C：故障诊断（独立执行）
- [x] 测试原生库加载失败、模型缺失/无效、内存不足、未知错误分类与脱敏。
- [x] 在已有异常链分类，错误信息提供失败阶段和针对性建议，不再统一建议重装模型。
- [x] “AI 与背景”增加用户主动的本机检查、结果预览和显式保存导出；不加载真实权重、不联网、不自动安装依赖。
- [x] 报告白名单字段，禁止路径、文件名、用户名、原始日志/异常正文、个人知识。
- [x] 针对性测试先红后绿，报告文件和验证命令。

## 集成与验证
- [x] 合并检查各子任务；全量 Release 构建/测试；检查深色面板离屏渲染。
- [x] 独立审查：偏好事务、答案竞态、诊断安全边界与原功能回归；7 项发现均补测修复，独立复核关闭。
- [x] docs/test.md 记录测试数、条件跳过、未完成实机验证和已知风险。
- [x] 交付代码和验证结果，不推送、不发布、不覆盖正式产物。

## 当前进度
- 三项功能已实现；未改版本号、未打包、未推送或发布。
- 最终全量 763 通过、0 失败、11 条条件跳过，包含真实模型 5 场景与抢占恢复；审查问题和背景主题遗漏已修复并回归。
- 风险：自然语言主题可能遗漏；诊断不能把文件存在当作可加载证明；Win10 20H2 异机仍待用户验收。
