using System.Reflection;
using ImageToolkit.Domain.Models;
using ImageToolkit.Infrastructure.Imaging;
using Microsoft.ML.OnnxRuntime;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class AiFailureDiagnosticsTests
{
    public static IEnumerable<object[]> Failures()
    {
        yield return [new Exception("private", new TypeInitializationException(
            "Microsoft.ML.OnnxRuntime.NativeMethods", new DllNotFoundException("private"))),
            "ai.native-runtime", "AI 运行时"];
        yield return [new BadImageFormatException("private"), "ai.native-runtime", "AI 运行时"];
        yield return [new EntryPointNotFoundException("private"), "ai.native-runtime", "AI 运行时"];
        yield return [new TypeInitializationException("Microsoft.ML.OnnxRuntime.NativeMethods",
            new FileNotFoundException("private")), "ai.native-runtime", "AI 运行时"];
        yield return [new Exception("private", new FileNotFoundException("private")),
            "ai.model-missing", "AI 模型"];
        yield return [new InvalidDataException("private"), "ai.inference-failed", "AI 推理"];
        yield return [new Exception("private", new OutOfMemoryException("private")),
            "ai.memory", "AI 推理"];
        yield return [new InvalidOperationException("private"), "ai.inference-failed", "AI 推理"];
        yield return [new TypeInitializationException("OtherComponent", new Exception("private")),
            "ai.inference-failed", "AI 推理"];
        yield return [new AggregateException(new Exception("private"), new EntryPointNotFoundException("private")),
            "ai.native-runtime", "AI 运行时"];
        yield return [OnnxFailure("InvalidProtobuf", "private"), "ai.model-invalid", "AI 模型"];
        yield return [OnnxFailure("InvalidGraph", "private"), "ai.model-invalid", "AI 模型"];
        yield return [new InvalidOperationException("private", OnnxFailure("Fail", "BFCArena private")),
            "ai.memory", "AI 推理"];
        yield return [OnnxFailure("InvalidArgument", "private"), "ai.inference-failed", "AI 推理"];
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void Classifies_nested_failures_without_disclosing_exception_text(
        Exception failure, string code, string stage)
    {
        var result = Classify(failure);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(stage, result.Diagnostic.Stage);
        Assert.DoesNotContain("private", result.Message);
        Assert.DoesNotContain("private", result.Diagnostic.TechnicalMessage ?? "");
        Assert.Contains("原图保持不变", result.Message);
        if (code is "ai.native-runtime" or "ai.memory" or "ai.inference-failed")
        {
            Assert.DoesNotContain(result.Diagnostic.Suggestions, item =>
                item.Contains("重装") || item.Contains("重新安装"));
        }
    }

    [Fact]
    public void Native_failure_takes_priority_over_wrapper_model_error()
    {
        var result = Classify(new InvalidDataException("private",
            new TypeInitializationException("NativeMethods",
                new DllNotFoundException("private"))));
        Assert.Equal("ai.native-runtime", result.ErrorCode);
        Assert.Contains("无法确定", result.Message);
    }

    [Theory]
    [InlineData("无法读取图片像素。")]
    [InlineData("无法读取 AI 输出像素。")]
    [InlineData("其他数据读取失败。")]
    public void Pixel_or_unspecified_data_failures_do_not_blame_model(string message)
    {
        var result = Classify(new Exception("wrapper", new InvalidDataException(message)));
        Assert.Equal("ai.inference-failed", result.ErrorCode);
        Assert.DoesNotContain(result.Diagnostic.Suggestions,
            suggestion => suggestion.Contains("模型") || suggestion.Contains("导入"));
    }

    [Theory]
    [InlineData("AI 模型输入必须是 float32[1,3,H,W] NCHW RGB 张量。")]
    [InlineData("AI 模型包含多个输出且没有名为 alpha 的输出，无法确定遮罩。")]
    [InlineData("AI 模型输出必须是 float32[1,1,H,W] alpha 张量。")]
    [InlineData("AI 模型输出的遮罩尺寸不正确。")]
    [InlineData("AI 模型输出包含 NaN 或 Infinity，无法生成有效 alpha。")]
    public void Explicit_model_validation_failures_remain_model_invalid(string message)
    {
        Assert.Equal("ai.model-invalid", Classify(new InvalidDataException(message)).ErrorCode);
    }

    private static ImageProcessingStageException Classify(Exception exception) =>
        (ImageProcessingStageException)typeof(MagickImageProcessor)
            .GetMethod("CreateAiException", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [exception])!;

    private static Exception OnnxFailure(string code, string message) =>
        (Exception)Activator.CreateInstance(typeof(OnnxRuntimeException),
            BindingFlags.NonPublic | BindingFlags.Instance, null,
            [Enum.Parse(typeof(OnnxRuntimeException).Assembly.GetType("Microsoft.ML.OnnxRuntime.ErrorCode")!, code), message],
            null)!;
}
