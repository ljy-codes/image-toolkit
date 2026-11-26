# 本地验收图片

此目录只保存使用说明。下载图片、来源清单和生成的大图放在 Git 忽略的 `downloaded/`，不提交源图或处理产物。

```powershell
& ./scripts/download-acceptance-images.ps1 -TargetCount 8 -SceneKeys @('portrait','product','animal','landscape')
```

`downloaded/source/` 存放 Wikimedia Commons 缩略图，`sources.csv` 和 `sources.json` 保存来源、许可和哈希。下载前检查响应长度，下载后检查实际大小；单文件上限 300 MiB。

资源探针可在 `downloaded/generated/` 逐行生成 1/12/24/48 MP 高熵 BMP，单张最大约 144 MB；详见 `tools/ImageToolkit.ResourceProbe/README.md`。只在本机运行，不将图像内容发送到对话。

普通回归不自动下载或加载生产 AI 模型。超过 300 MB 的文件只检查路径和长度，不作为本轮自动化输入；真实模型未执行必须在 `docs/test.md` 明确记录。
