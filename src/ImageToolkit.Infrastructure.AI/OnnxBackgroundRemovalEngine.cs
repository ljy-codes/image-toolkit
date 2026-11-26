using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Collections.Concurrent;

namespace ImageToolkit.Infrastructure.AI;

public sealed class OnnxBackgroundRemovalEngine :
    IBackgroundRemovalEngine,
    IDisposable
{
    private readonly IAiModelManager _modelManager;
    private readonly ImageResourceBudget _budget;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly ConcurrentDictionary<string, InferenceSession> _sessions =
        new(StringComparer.OrdinalIgnoreCase);

    public OnnxBackgroundRemovalEngine(
        IAiModelManager modelManager,
        ImageResourceBudget? budget = null)
    {
        _modelManager = modelManager;
        _budget = budget ?? ImageResourceBudget.Default;
    }

    public async Task RemoveBackgroundAsync(
        Stream input,
        Stream output,
        BackgroundRemovalMode mode,
        CancellationToken cancellationToken)
    {
        if (mode == BackgroundRemovalMode.Disabled)
        {
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            return;
        }

        var modelPath = await _modelManager.GetModelPathAsync(
            AiModelManifest.HrMattingModelId,
            cancellationToken).ConfigureAwait(false);

        await _inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var image = new MagickImage(input);
            _budget.ValidateDimensions(
                checked((int)image.Width),
                checked((int)image.Height),
                "AI");
            var session = _sessions.GetOrAdd(
                modelPath,
                static path =>
                {
                    using var options = CreateSessionOptions();
                    return new InferenceSession(path, options);
                });
            var inputName = session.InputMetadata.Keys.First();
            var (inputWidth, inputHeight) = ResolveInputSize(
                session.InputMetadata[inputName].Dimensions);
            _budget.ValidateTensor(inputWidth, inputHeight, "AI输入");
            var tensor = CreateInputTensor(image, inputWidth, inputHeight);
            using var results = session.Run(
            [
                NamedOnnxValue.CreateFromTensor(inputName, tensor)
            ]);
            var outputName = ResolveOutputName(
                results.Select(result => result.Name).ToArray());
            var maskTensor = results
                .Single(result =>
                    string.Equals(
                        result.Name,
                        outputName,
                        StringComparison.OrdinalIgnoreCase))
                .AsTensor<float>();
            ApplyMask(image, maskTensor);
            image.Format = MagickFormat.Png;
            image.Write(output);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OutOfMemoryException exception)
        {
            throw CreateMemoryException(exception);
        }
        catch (OnnxRuntimeException exception)
            when (IsMemoryAllocationFailure(exception.Message))
        {
            throw CreateMemoryException(exception);
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }

        _sessions.Clear();
        _inferenceGate.Dispose();
    }

    private static (int Width, int Height) ResolveInputSize(
        IReadOnlyList<int> dimensions)
    {
        if (dimensions.Count != 4 ||
            dimensions[0] != 1 ||
            dimensions[1] != 3 ||
            dimensions[2] <= 0 ||
            dimensions[3] <= 0)
        {
            throw new InvalidDataException(
                "AI 模型输入必须是 float32[1,3,H,W] NCHW RGB 张量。");
        }

        var height = dimensions[^2];
        var width = dimensions[^1];
        return (width, height);
    }

    private static SessionOptions CreateSessionOptions() =>
        new()
        {
            EnableCpuMemArena = false,
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };

    private static bool IsMemoryAllocationFailure(string message) =>
        message.Contains("allocate memory", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("memory allocation", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("not enough memory", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("bad_alloc", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("BFCArena", StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException CreateMemoryException(
        Exception exception) =>
        new(
            "BiRefNet HR Matting 推理内存不足。" +
            "建议至少 16 GB 内存，推荐 32 GB，并关闭其他占用大量内存的程序后重试。",
            exception);

    private static string ResolveOutputName(
        IReadOnlyCollection<string> outputNames)
    {
        var alphaName = outputNames.FirstOrDefault(
            name => string.Equals(
                name,
                "alpha",
                StringComparison.OrdinalIgnoreCase));
        if (alphaName is not null)
        {
            return alphaName;
        }

        if (outputNames.Count == 1)
        {
            return outputNames.Single();
        }

        throw new InvalidDataException(
            "AI 模型包含多个输出且没有名为 alpha 的输出，无法确定遮罩。");
    }

    private static DenseTensor<float> CreateInputTensor(
        MagickImage source,
        int inputWidth,
        int inputHeight)
    {
        using var resized = source.Clone();
        resized.BackgroundColor = MagickColors.White;
        if (resized.HasAlpha)
        {
            resized.Alpha(AlphaOption.Remove);
        }

        resized.ColorSpace = ColorSpace.sRGB;
        resized.Resize(new MagickGeometry((uint)inputWidth, (uint)inputHeight)
        {
            IgnoreAspectRatio = true
        });
        var bytes = resized.GetPixels().ToByteArray(PixelMapping.RGB)
            ?? throw new InvalidDataException("无法读取图片像素。");
        var tensor = new DenseTensor<float>(
            new[] { 1, 3, inputHeight, inputWidth });
        var means = new[] { 0.485f, 0.456f, 0.406f };
        var standardDeviations = new[] { 0.229f, 0.224f, 0.225f };

        for (var y = 0; y < inputHeight; y++)
        {
            for (var x = 0; x < inputWidth; x++)
            {
                var pixelOffset = (y * inputWidth + x) * 3;
                for (var channel = 0; channel < 3; channel++)
                {
                    var value = bytes[pixelOffset + channel] / 255f;
                    tensor[0, channel, y, x] =
                        (value - means[channel]) / standardDeviations[channel];
                }
            }
        }

        return tensor;
    }

    private static void ApplyMask(MagickImage image, Tensor<float> tensor)
    {
        if (tensor.Dimensions.Length != 4 ||
            tensor.Dimensions[0] != 1 ||
            tensor.Dimensions[1] != 1)
        {
            throw new InvalidDataException(
                "AI 模型输出必须是 float32[1,1,H,W] alpha 张量。");
        }

        var maskHeight = tensor.Dimensions[^2];
        var maskWidth = tensor.Dimensions[^1];
        if (maskWidth <= 0 || maskHeight <= 0)
        {
            throw new InvalidDataException("AI 模型输出的遮罩尺寸不正确。");
        }

        var planeSize = maskWidth * maskHeight;
        var values = tensor.ToArray();
        if (values.Length != planeSize)
        {
            throw new InvalidDataException("AI 模型输出的遮罩尺寸不正确。");
        }

        var probabilities = new float[planeSize];
        for (var index = 0; index < planeSize; index++)
        {
            var value = values[index];
            if (!float.IsFinite(value))
            {
                throw new InvalidDataException(
                    "AI 模型输出包含 NaN 或 Infinity，无法生成有效 alpha。");
            }

            probabilities[index] = Math.Clamp(value, 0f, 1f);
        }

        var maskBytes = new byte[planeSize * 3];
        for (var index = 0; index < planeSize; index++)
        {
            var value = (byte)Math.Round(probabilities[index] * 255);
            var offset = index * 3;
            maskBytes[offset] = value;
            maskBytes[offset + 1] = value;
            maskBytes[offset + 2] = value;
        }

        using var mask = new MagickImage(
            maskBytes,
            new PixelReadSettings(
                (uint)maskWidth,
                (uint)maskHeight,
                StorageType.Char,
                PixelMapping.RGB));
        mask.Resize(new MagickGeometry(image.Width, image.Height)
        {
            IgnoreAspectRatio = true
        });
        mask.ColorSpace = ColorSpace.Gray;
        image.Alpha(AlphaOption.Activate);
        image.Composite(mask, CompositeOperator.CopyAlpha);
        DecontaminateSoftEdges(image);
    }

    private static void DecontaminateSoftEdges(MagickImage image)
    {
        const int searchRadius = 4;
        var width = checked((int)image.Width);
        var height = checked((int)image.Height);
        var source = image.GetPixels().ToByteArray(PixelMapping.RGBA)
            ?? throw new InvalidDataException("无法读取 AI 输出像素。");
        var result = (byte[])source.Clone();

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 4;
                var alpha = source[offset + 3];
                if (alpha is <= 8 or >= 248)
                {
                    continue;
                }

                var nearestOffset = -1;
                var nearestDistance = int.MaxValue;
                var minY = Math.Max(0, y - searchRadius);
                var maxY = Math.Min(height - 1, y + searchRadius);
                var minX = Math.Max(0, x - searchRadius);
                var maxX = Math.Min(width - 1, x + searchRadius);
                for (var neighborY = minY; neighborY <= maxY; neighborY++)
                {
                    for (var neighborX = minX; neighborX <= maxX; neighborX++)
                    {
                        var neighborOffset =
                            (neighborY * width + neighborX) * 4;
                        if (source[neighborOffset + 3] < 248)
                        {
                            continue;
                        }

                        var deltaX = neighborX - x;
                        var deltaY = neighborY - y;
                        var distance = deltaX * deltaX + deltaY * deltaY;
                        if (distance >= nearestDistance)
                        {
                            continue;
                        }

                        nearestDistance = distance;
                        nearestOffset = neighborOffset;
                    }
                }

                if (nearestOffset < 0)
                {
                    continue;
                }

                var normalizedAlpha = alpha / 255d;
                var strength = Math.Pow(1d - normalizedAlpha, 0.7d) * 0.85d;
                for (var channel = 0; channel < 3; channel++)
                {
                    result[offset + channel] = (byte)Math.Clamp(
                        Math.Round(
                            source[offset + channel] * (1d - strength) +
                            source[nearestOffset + channel] * strength),
                        0d,
                        255d);
                }
            }
        }

        using var pixels = image.GetPixels();
        pixels.SetByteArea(0, 0, (uint)width, (uint)height, result);
    }

}
