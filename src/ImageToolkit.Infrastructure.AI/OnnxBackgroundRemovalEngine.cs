using ImageMagick;
using System.Diagnostics;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Interfaces;
using ImageToolkit.Domain.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageToolkit.Infrastructure.AI;

public sealed class OnnxBackgroundRemovalEngine :
    IBackgroundRemovalEngine,
    IDisposable
{
    private readonly IAiModelManager _modelManager;
    private readonly ImageResourceBudget _budget;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly object _sessionGate = new();
    private InferenceSession? _session;
    private (string Path, long Length, DateTime Modified, string? Version)? _sessionIdentity;
    private bool _disposed;

    public OnnxBackgroundRemovalEngine(
        IAiModelManager modelManager,
        ImageResourceBudget? budget = null)
    {
        _modelManager = modelManager;
        _budget = budget ?? ImageResourceBudget.Default;
        if (modelManager is LocalAiModelManager localManager)
        {
            localManager.ModelsChanging += ResetSession;
        }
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

        await _inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var modelLease = _modelManager is LocalAiModelManager localManager
                ? await localManager.AcquireUsageAsync(cancellationToken).ConfigureAwait(false)
                : null;
            var modelPath = _modelManager is LocalAiModelManager lockedManager
                ? lockedManager.GetModelPathUnderLease(AiModelManifest.HrMattingModelId)
                : await _modelManager.GetModelPathAsync(
                    AiModelManifest.HrMattingModelId, cancellationToken).ConfigureAwait(false);
            using var bufferedInput = input.CanSeek ? null : new FileStream(
                Path.Combine(Path.GetTempPath(), $"image-toolkit-ai-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            if (bufferedInput is not null)
            {
                await input.CopyToAsync(bufferedInput, cancellationToken).ConfigureAwait(false);
                bufferedInput.Position = 0;
            }

            var imageInput = bufferedInput ?? input;
            var position = imageInput.Position;
            using (var header = new MagickImage())
            {
                header.Ping(imageInput);
                _budget.ValidateDimensions(
                    checked((int)header.Width), checked((int)header.Height), "AI");
            }

            imageInput.Position = position;
            var session = GetSession(modelPath);
            var inputName = session.InputMetadata.Keys.First();
            var (inputWidth, inputHeight) = ResolveInputSize(
                session.InputMetadata[inputName].Dimensions);
            _budget.ValidateTensor(inputWidth, inputHeight, "AI输入");
            var tensor = CreateInputTensor(
                imageInput, inputWidth, inputHeight, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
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
            cancellationToken.ThrowIfCancellationRequested();
            if (maskTensor.Dimensions.Length == 4)
            {
                _budget.ValidateTensor(
                    maskTensor.Dimensions[^1],
                    maskTensor.Dimensions[^2],
                    "AI输出");
            }
            // Preprocessing owns and releases its resized image before the full RGBA result is read.
            imageInput.Position = position;
            using var image = new MagickImage(imageInput);
            _budget.ValidateDimensions(
                checked((int)image.Width), checked((int)image.Height), "AI");
            ApplyMaskWithCancellation(image, maskTensor, cancellationToken);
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
        _inferenceGate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_modelManager is LocalAiModelManager localManager)
            {
                localManager.ModelsChanging -= ResetSession;
            }

            ResetSession();
        }
        finally
        {
            // Keep the semaphore alive so already queued callers can observe
            // disposal safely instead of racing a disposed wait handle.
            _inferenceGate.Release();
        }
    }

    private InferenceSession GetSession(string modelPath)
    {
        lock (_sessionGate)
        {
            var file = new FileInfo(modelPath);
            var identity = (file.FullName, file.Length, file.LastWriteTimeUtc,
                _modelManager is LocalAiModelManager
                    ? LocalAiModelManager.GetModelVersionUnderLease(modelPath)
                    : null);
            if (_session is not null && _sessionIdentity == identity)
            {
                return _session;
            }

            _session?.Dispose();
            _session = null;
            _sessionIdentity = null;
            using var options = CreateSessionOptions();
            var started = Stopwatch.GetTimestamp();
            _session = new InferenceSession(modelPath, options);
            _sessionIdentity = identity;
            Trace.WriteLine(
                $"ai.session.created duration.ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} bytes={file.Length}");
            return _session;
        }
    }

    private void ResetSession()
    {
        lock (_sessionGate)
        {
            var hadSession = _session is not null;
            _session?.Dispose();
            _session = null;
            _sessionIdentity = null;
            if (hadSession) Trace.WriteLine("ai.session.disposed");
        }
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
        Stream source,
        int inputWidth,
        int inputHeight,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var resized = new MagickImage(source);
        resized.Resize(new MagickGeometry((uint)inputWidth, (uint)inputHeight)
        {
            IgnoreAspectRatio = true
        });
        resized.BackgroundColor = MagickColors.White;
        if (resized.HasAlpha)
        {
            resized.Alpha(AlphaOption.Remove);
        }

        resized.ColorSpace = ColorSpace.sRGB;
        var tensor = new DenseTensor<float>(
            new[] { 1, 3, inputHeight, inputWidth });
        var values = tensor.Buffer.Span;
        var planeSize = checked(inputWidth * inputHeight);
        var channelCount = checked((int)resized.ChannelCount);
        using var pixels = resized.GetPixels();
        for (var y = 0; y < inputHeight; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = pixels.GetReadOnlyArea(0, y, (uint)inputWidth, 1);
            for (var x = 0; x < inputWidth; x++)
            {
                var pixelOffset = x * channelCount;
                var offset = y * inputWidth + x;
                values[offset] = (bytes[pixelOffset] / 255f - 0.485f) / 0.229f;
                values[planeSize + offset] = (bytes[pixelOffset + 1] / 255f - 0.456f) / 0.224f;
                values[2 * planeSize + offset] = (bytes[pixelOffset + 2] / 255f - 0.406f) / 0.225f;
            }
        }

        return tensor;
    }

    private static void ApplyMask(MagickImage image, Tensor<float> tensor) =>
        ApplyMaskWithCancellation(image, tensor, CancellationToken.None);

    private static void ApplyMaskWithCancellation(
        MagickImage image, Tensor<float> tensor, CancellationToken cancellationToken)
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

        var planeSize = checked(maskWidth * maskHeight);
        if (tensor.Length != planeSize)
        {
            throw new InvalidDataException("AI 模型输出的遮罩尺寸不正确。");
        }

        var maskBytes = new byte[planeSize];
        var index = 0;
        foreach (var value in tensor)
        {
            if (index % maskWidth == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!float.IsFinite(value))
            {
                throw new InvalidDataException(
                    "AI 模型输出包含 NaN 或 Infinity，无法生成有效 alpha。");
            }

            maskBytes[index++] = (byte)Math.Round(Math.Clamp(value, 0f, 1f) * 255);
        }

        using var mask = new MagickImage(
            maskBytes,
            new PixelReadSettings(
                (uint)maskWidth,
                (uint)maskHeight,
                StorageType.Char,
                "I"));
        mask.Resize(new MagickGeometry(image.Width, image.Height)
        {
            IgnoreAspectRatio = true
        });
        mask.ColorSpace = ColorSpace.Gray;
        image.Alpha(AlphaOption.Activate);
        image.Composite(mask, CompositeOperator.CopyAlpha);
        DecontaminateSoftEdgesWithCancellation(image, cancellationToken);
    }

    private static void DecontaminateSoftEdges(MagickImage image) =>
        DecontaminateSoftEdgesWithCancellation(image, CancellationToken.None);

    private static void DecontaminateSoftEdgesWithCancellation(
        MagickImage image, CancellationToken cancellationToken)
    {
        const int searchRadius = 4;
        var width = checked((int)image.Width);
        var height = checked((int)image.Height);
        const int blockRows = 64;
        using var pixels = image.GetPixels();
        for (var blockY = 0; blockY < height; blockY += blockRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = Math.Min(blockRows, height - blockY);
            var startY = Math.Max(0, blockY - searchRadius);
            var endY = Math.Min(height, blockY + rows + searchRadius);
            var source = pixels.ToByteArray(
                0, startY, (uint)width, (uint)(endY - startY), PixelMapping.RGBA)
                ?? throw new InvalidDataException("无法读取 AI 输出像素。");
            var result = new byte[checked(rows * width * 4)];
            source.AsSpan((blockY - startY) * width * 4, result.Length).CopyTo(result);

            for (var y = blockY; y < blockY + rows; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var x = 0; x < width; x++)
                {
                    var offset = ((y - startY) * width + x) * 4;
                    var resultOffset = ((y - blockY) * width + x) * 4;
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
                                ((neighborY - startY) * width + neighborX) * 4;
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
                        result[resultOffset + channel] = (byte)Math.Clamp(
                            Math.Round(
                                source[offset + channel] * (1d - strength) +
                                source[nearestOffset + channel] * strength),
                            0d,
                            255d);
                    }
                }
            }

            pixels.SetByteArea(0, blockY, (uint)width, (uint)rows, result);
        }
    }

}
