using System.Runtime.InteropServices;

namespace ImageToolkit.Domain.Models;

public enum AiModelInstallationCheck { InstalledMarkerValid, MissingOrInvalidMarker, Unavailable }
public enum AiNativeBinaryCheck { CandidatePresent, NotFound, Unavailable }

/// <summary>
/// Allowlisted snapshot: no free-form strings, exception objects, paths or model metadata.
/// The text below is both the preview and the complete export.
/// </summary>
public sealed record AiLocalDiagnosticReport(
    Version ApplicationVersion,
    Version RuntimeVersion,
    Architecture ProcessArchitecture,
    Architecture OsArchitecture,
    bool IsWindows,
    AiNativeBinaryCheck NativeBinary,
    AiModelInstallationCheck ModelInstallation,
    Version? OperatingSystemVersion = null)
{
    public string ToPreviewText() =>
        "AI 抠图本机检查（仅本次主动检查）\n" +
        $"应用版本：{ApplicationVersion}\n" +
        $".NET 运行时版本：{RuntimeVersion}\n" +
        $"操作系统类别：{(IsWindows ? "Windows" : "其他")}\n" +
        $"系统版本：{OperatingSystemVersion?.ToString() ?? "未记录"}\n" +
        $"进程架构：{FormatArchitecture(ProcessArchitecture)}\n" +
        $"系统架构：{FormatArchitecture(OsArchitecture)}\n" +
        $"原生运行时文件：{NativeBinary switch
        {
            AiNativeBinaryCheck.CandidatePresent => "发现候选文件",
            AiNativeBinaryCheck.NotFound => "在已知应用位置未发现候选文件",
            _ => "无法读取"
        }}\n" +
        $"受支持抠图模型安装状态：{ModelInstallation switch
        {
            AiModelInstallationCheck.InstalledMarkerValid => "安装标记有效",
            AiModelInstallationCheck.MissingOrInvalidMarker => "缺失或安装标记无效",
            _ => "无法读取"
        }}\n\n" +
        "检查范围：仅运行时信息、已知位置文件存在性及模型安装标记；未加载推理权重，未联网，未执行安装程序。\n" +
        "限制：原生文件存在不代表其依赖可加载；未发现也不能证明其他位置不存在。" +
        "系统版本仅记录运行时返回的版本号，不据此判断兼容性。" +
        "模型安装标记有效不代表模型内容完整；未验证权重哈希、推理可用性或内存是否足够。\n" +
        "建议：运行时故障请核对发行包与本机环境；" +
        "模型状态异常时先检查安装状态，再按需手动导入受支持模型。\n" +
        "隐私：此报告不含路径、用户名、文件名、原始异常、日志、图片或个人知识；仅显式保存时写入文件。";

    private static string FormatArchitecture(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "x64",
        Architecture.X86 => "x86",
        Architecture.Arm64 => "arm64",
        Architecture.Arm => "arm",
        _ => "其他"
    };
}
