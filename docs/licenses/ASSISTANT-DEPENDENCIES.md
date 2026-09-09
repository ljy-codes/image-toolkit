# 3.0.0 助手与知识库依赖许可记录

记录日期：2026-09-08。**本地开发、尚未正式发布。** 本页按当前本地 NuGet nuspec、还原资产及官方许可证原文整理，不代表所有回答质量或最终发布产物已验收。

## 1. 本地包依据

复核缓存为开发空间 `.nuget/packages`，版本来自 `Directory.Packages.props` 和对应项目 `obj/project.assets.json`。逐个读取下列本地包内的 `.nuspec`，未通过猜测或统一套用 MIT 来填写许可证。

| 包 | 实际版本 | 本地 nuspec 许可 |
| --- | --- | --- |
| LLamaSharp | 0.27.0 | MIT |
| LLamaSharp.Backend.Cpu | 0.27.0 | MIT |
| Microsoft.Data.Sqlite | 10.0.11 | MIT |
| Microsoft.Data.Sqlite.Core | 10.0.11 | MIT |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.12 | **Apache-2.0** |
| SQLitePCLRaw.core | 2.1.12 | **Apache-2.0** |
| SQLitePCLRaw.provider.e_sqlite3 | 2.1.12 | **Apache-2.0** |
| SQLitePCLRaw.lib.e_sqlite3 | 2.1.12 | **Apache-2.0** |

SQLitePCLRaw 的四个包均声明 `Copyright 2014-2024 SourceGear, LLC`、作者 Eric Sink。**原生包也明确声明 Apache-2.0**；不能因为它装载 SQLite，就将这个包改标 MIT 或“无许可证”。SQLite 引擎本身的上游 [public domain 说明](https://www.sqlite.org/copyright.html) 与封装/构建包的声明分开记录。

LLamaSharp 的 nuspec 指定源码提交 `7cbbc45e421d55794d5050d126e0b96511007007`，releaseNotes 声明 llama.cpp 修订 `3f7c29d318e317b63f54c558bc69803963d7d88c`。CPU backend nuspec 未提供独立源码 commit，因此这里不把上述 llama.cpp 修订冒称为对包内每个原生二进制的可重现构建证明。

版权原文存在上游记录差异，均保留而不自行改年：

- LLamaSharp nuspec 为 `MIT, SciSharp STACK 2026`；固定源码 LICENSE 为 `Copyright (c) 2025 SciSharp STACK`。
- CPU backend 包声明 `Copyright 2023 The llama.cpp Authors`；固定 llama.cpp LICENSE 为 `Copyright (c) 2023-2026 The ggml authors`。
- Microsoft.Data.Sqlite nuspec 为 Microsoft Corporation；固定 EF Core 源码许可证保留 `.NET Foundation and Contributors`。

## 2. Worker 实际还原的其他依赖

以下也是本机 `ImageToolkit.Assistant.Worker/obj/project.assets.json` 中的实际条目，其本地 nuspec 均声明 MIT；**主应用与 worker 是独立依赖图**，不要用主应用 Logging 10.0.0 替代 worker 实际的 10.0.5。

| 包 | 版本 | 原文覆盖 |
| --- | --- | --- |
| CommunityToolkit.HighPerformance | 8.4.2 | `CommunityToolkit.HighPerformance-8.4.2-LICENSE.txt` |
| Microsoft.Bcl.AsyncInterfaces | 10.0.5 | `dotnet-runtime-10.0.5-LICENSE.txt` |
| Microsoft.Bcl.Memory | 10.0.5 | 同上 |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.5 | 同上 |
| Microsoft.Extensions.Logging.Abstractions | 10.0.5 | 同上 |
| System.Numerics.Tensors | 10.0.5 | 同上 |
| Microsoft.Extensions.AI.Abstractions | 10.4.1 | `Microsoft.Extensions.AI.Abstractions-10.4.1-LICENSE.txt` |
| System.Interactive.Async | 7.0.0 | `System.Linq.Async-7.0.0-LICENSE.txt` |
| System.Linq.Async | 7.0.0 | 同上 |

包存在 AI abstractions 不表示产品使用在线服务；助手实际功能为本机 CPU worker，不能仅凭依赖名称描述为联网问答。

## 3. 官方原文来源

所有下列文本于本次文档任务从官方仓库固定提交或版本 tag 获取，原文不改写。固定来源与本地副本一一对应：

| 本地文件 | 官方来源 |
| --- | --- |
| [LLamaSharp-0.27.0-LICENSE.txt](LLamaSharp-0.27.0-LICENSE.txt) | [SciSharp/LLamaSharp @ 7cbbc45](https://raw.githubusercontent.com/SciSharp/LLamaSharp/7cbbc45e421d55794d5050d126e0b96511007007/LICENSE) |
| [llama.cpp-LICENSE.txt](llama.cpp-LICENSE.txt) | [ggml-org/llama.cpp @ 3f7c29d](https://raw.githubusercontent.com/ggml-org/llama.cpp/3f7c29d318e317b63f54c558bc69803963d7d88c/LICENSE) |
| [Microsoft.Data.Sqlite-10.0.11-LICENSE.txt](Microsoft.Data.Sqlite-10.0.11-LICENSE.txt) | [dotnet/dotnet @ e2f47b0 / src/efcore/LICENSE.txt](https://raw.githubusercontent.com/dotnet/dotnet/e2f47b0110ed922f21a1522da67279133ce28f32/src/efcore/LICENSE.txt) |
| [SQLitePCLRaw-2.1.12-LICENSE.txt](SQLitePCLRaw-2.1.12-LICENSE.txt) | [ericsink/SQLitePCL.raw @ v2.1.12](https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v2.1.12/LICENSE.TXT) |
| [CommunityToolkit.HighPerformance-8.4.2-LICENSE.txt](CommunityToolkit.HighPerformance-8.4.2-LICENSE.txt) | [CommunityToolkit/dotnet @ 35dfe7b](https://raw.githubusercontent.com/CommunityToolkit/dotnet/35dfe7b12da0e64384bfaec7ebc0883196a89f9f/License.md) |
| [dotnet-runtime-10.0.5-LICENSE.txt](dotnet-runtime-10.0.5-LICENSE.txt) | [dotnet/dotnet @ a612c2a / src/runtime/LICENSE.TXT](https://raw.githubusercontent.com/dotnet/dotnet/a612c2a1056fe3265387ae3ff7c94eba1505caf9/src/runtime/LICENSE.TXT) |
| [Microsoft.Extensions.AI.Abstractions-10.4.1-LICENSE.txt](Microsoft.Extensions.AI.Abstractions-10.4.1-LICENSE.txt) | [dotnet/extensions @ b797b53](https://raw.githubusercontent.com/dotnet/extensions/b797b53993672eae537cf2cebe6ad3cf58c507e6/LICENSE) |
| [System.Linq.Async-7.0.0-LICENSE.txt](System.Linq.Async-7.0.0-LICENSE.txt) | [dotnet/reactive @ b1b81fb](https://raw.githubusercontent.com/dotnet/reactive/b1b81fbfe09298655b4dae5cfe0c2269e7323f4e/LICENSE) |
| [Qwen3-1.7B-GGUF-LICENSE.txt](Qwen3-1.7B-GGUF-LICENSE.txt) | [Qwen/Qwen3-1.7B-GGUF @ 90862c4](https://huggingface.co/Qwen/Qwen3-1.7B-GGUF/resolve/90862c4b9d2787eaed51d12237eafdfe7c5f6077/LICENSE) |
| [Qwen3-4B-GGUF-LICENSE.txt](Qwen3-4B-GGUF-LICENSE.txt) | [Qwen/Qwen3-4B-GGUF @ bc64014](https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/bc640142c66e1fdd12af0bd68f40445458f3869b/LICENSE) |

Qwen3 权重的 Apache-2.0 与上述代码许可不同，模型来源、大小、哈希和不随包分发策略详见 [ASSISTANT-MODELS.md](ASSISTANT-MODELS.md)。

### 下载原文 SHA256

这些哈希对应本次下载保存的许可证字节，不是 NuGet 包或模型哈希；后续若工具转换换行符，会改变文本文件哈希，届时应重新核对原文，不应把它误报为模型损坏。

```text
1E1101B893F295B4526DA2C167E4234610F1078E2FE43A0E814C1A883656877B  CommunityToolkit.HighPerformance-8.4.2-LICENSE.txt
CFC21F5E8BD655AE997EEC916138B707B1D290B83272C02A95C9F821B8C87310  dotnet-runtime-10.0.5-LICENSE.txt
94F29BBED6A22C35B992C5C6EBF0E7C92F13B836B90F36F461C9CF2F0F1D010D  llama.cpp-LICENSE.txt
86D814671934E4F3CAA669C825E4DAD4A8D7AAF829D9B380F05DC8555E7CF5ED  LLamaSharp-0.27.0-LICENSE.txt
AE48DF11A335DC1A615F4F938B69CBA73BCF4485C4F97AF49B38EFB0F216353B  Microsoft.Data.Sqlite-10.0.11-LICENSE.txt
47F0AD8BA753EAE5DE6178291CD8F38BBB42D2368B177F8E11714AD17C701275  Microsoft.Extensions.AI.Abstractions-10.4.1-LICENSE.txt
5DE36594C10839788A8C589443A8EF9D8B8D17C65A1B5807206AE037FC36C6BD  Qwen3-1.7B-GGUF-LICENSE.txt
5DE36594C10839788A8C589443A8EF9D8B8D17C65A1B5807206AE037FC36C6BD  Qwen3-4B-GGUF-LICENSE.txt
CFC7749B96F63BD31C3C42B5C471BF756814053E847C10F3EB003417BC523D30  SQLitePCLRaw-2.1.12-LICENSE.txt
CFC21F5E8BD655AE997EEC916138B707B1D290B83272C02A95C9F821B8C87310  System.Linq.Async-7.0.0-LICENSE.txt
```

## 4. 文档交付与后续边界

- `THIRD-PARTY-NOTICES.txt` 汇总软件与可选模型；本目录保留官方许可证原文。文档可随安装包提供，但 **GGUF/ONNX 权重不随包提供**。
- 本页覆盖本次助手/知识库新增依赖及核对到的 worker 传递依赖，不是整个产品的完整 SBOM，也不能替代最终产物中其他托管/原生组件各自的 notices。
- 若依赖版本、CPU backend 或打包内容变化，应重新核对实际包及上游 notices，不沿用未经复核的版本声明。
- 本轮仅改文档，不运行构建、测试、安装器或发布命令，不据此确认最终安装包已经正确包含所有文件；实际打包与测试由主任务负责。
