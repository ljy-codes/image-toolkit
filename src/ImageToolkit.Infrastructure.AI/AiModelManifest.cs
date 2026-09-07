namespace ImageToolkit.Infrastructure.AI;

public sealed record AiModelManifest(
    string ModelId,
    string DisplayName,
    Uri DownloadUri,
    string FileName,
    long SizeBytes,
    string Sha256,
    string License,
    int InputWidth,
    int InputHeight)
{
    public const string HrMattingModelId = "birefnet-hr-matting";

    public static IReadOnlyList<AiModelManifest> Defaults { get; } =
    [
        new(
            HrMattingModelId,
            "BiRefNet HR Matting 高精度模型",
            new Uri(
                "https://huggingface.co/brurpo/onnx-models/resolve/" +
                "f409feaf70d7e18c77c20d528647d42c814e97fa/" +
                "background-removal/birefnet-hr-matting/fp32/model.onnx?download=true"),
            "birefnet-hr-matting.onnx",
            932_150_975,
            "A548A1F3307250766BEF50B174026B3CFA39A695BC1E42EC131C14FE82797FFD",
            "BiRefNet 上游 MIT；ONNX 转换由 brurpo/onnx-models 提供，安装包不包含模型文件",
            2048,
            2048)
    ];
}
