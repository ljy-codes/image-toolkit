namespace ImageToolkit.Domain.Models;

/// <summary>Classifies the observed failure, not an inferred root cause. Never copies exception text.</summary>
public static class AiFailureDiagnostics
{
    public static ImageProcessingStageException CreateException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var chain = Enumerate(exception).ToArray();
        var native = chain.Any(item =>
            item is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException ||
            item is TypeInitializationException initialization &&
            (initialization.TypeName == "NativeMethods" ||
             initialization.TypeName == "Microsoft.ML.OnnxRuntime.NativeMethods"));
        if (native)
        {
            return Create("ai.native-runtime", "AI 运行时",
                "AI 原生运行时未能加载或初始化；仅凭此错误无法确定具体原因。",
                ["使用“AI 与背景”中的本机检查核对进程架构和运行时文件状态。",
                 "文件存在不代表依赖可加载；可核对应用发行包与本机环境是否匹配。",
                 "关闭 AI 抠图可继续执行普通图片处理。"], exception);
        }

        if (chain.Any(item => item is OutOfMemoryException || IsOnnxMemoryFailure(item)))
        {
            return Create("ai.memory", "AI 推理", "AI 抠图发生内存分配失败。",
                ["关闭其他占用大量内存的程序后重试。", "关闭 AI 抠图可继续执行普通图片处理。"], exception);
        }

        if (chain.Any(item => item is FileNotFoundException or DirectoryNotFoundException))
        {
            return Create("ai.model-missing", "AI 模型", "AI 所需文件不可用，可能是模型尚未安装或其他所需文件缺失。",
                ["在“AI 与背景”区域检查模型安装状态。", "模型缺失时可从本地导入受支持模型，或主动选择安装。"], exception);
        }

        if (chain.Any(item => item is InvalidDataException &&
                             item.Message.Contains("未识别到", StringComparison.Ordinal)))
        {
            return Create("ai.subject-not-found", "AI 推理", "AI 抠图未识别到明确主体。",
                ["选择主体明确、与背景区分较明显的图片。", "全景或纹理图片可关闭 AI 抠图后继续处理。"], exception);
        }

        if (chain.Any(item => IsExplicitModelValidationFailure(item) || IsOnnxInvalidModel(item)))
        {
            return Create("ai.model-invalid", "AI 模型", "AI 模型或模型数据未通过有效性检查。",
                ["核对模型是否为当前版本支持的格式。", "确认模型无效时，可重新导入受支持的模型。"], exception);
        }

        return Create("ai.inference-failed", "AI 推理", "AI 抠图未完成，当前信息无法确定具体原因。",
            ["可先运行本机检查并查看结果。", "关闭 AI 抠图可继续执行普通图片处理。"], exception);
    }

    private static ImageProcessingStageException Create(
        string code, string stage, string message, IReadOnlyList<string> suggestions, Exception exception) =>
        new(code, new ProcessingDiagnostic(stage,
            message + " 本次未生成输出文件，原图保持不变。",
            code, null, null, suggestions), exception);

    // ONNX is an optional infrastructure dependency; inspect only its fixed error markers,
    // never display its free-form text or use arbitrary exception text as evidence.
    private static bool IsOnnxMemoryFailure(Exception exception) =>
        exception.GetType().FullName == "Microsoft.ML.OnnxRuntime.OnnxRuntimeException" &&
        new[] { "allocate memory", "memory allocation", "out of memory", "not enough memory", "bad_alloc", "BFCArena" }
            .Any(marker => exception.Message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static bool IsOnnxInvalidModel(Exception exception) =>
        exception.GetType().FullName == "Microsoft.ML.OnnxRuntime.OnnxRuntimeException" &&
        new[] { "[ErrorCode:InvalidProtobuf]", "[ErrorCode:InvalidGraph]", "[ErrorCode:NoModel]" }
            .Any(marker => exception.Message.Contains(marker, StringComparison.Ordinal));

    // InvalidDataException is also used for image/pixel I/O. Only the exact model-validation
    // messages emitted by the current engine establish model-invalid evidence.
    private static bool IsExplicitModelValidationFailure(Exception exception) =>
        exception is InvalidDataException && exception.Message is
            "AI 模型输入必须是 float32[1,3,H,W] NCHW RGB 张量。" or
            "AI 模型包含多个输出且没有名为 alpha 的输出，无法确定遮罩。" or
            "AI 模型输出必须是 float32[1,1,H,W] alpha 张量。" or
            "AI 模型输出的遮罩尺寸不正确。" or
            "AI 模型输出包含 NaN 或 Infinity，无法生成有效 alpha。";

    private static IEnumerable<Exception> Enumerate(Exception exception)
    {
        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(exception);
        while (pending.TryPop(out var current) && visited.Count < 64)
        {
            if (!visited.Add(current)) continue;
            yield return current;
            if (current is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            else if (current.InnerException is { } inner)
                pending.Push(inner);
        }
    }
}
