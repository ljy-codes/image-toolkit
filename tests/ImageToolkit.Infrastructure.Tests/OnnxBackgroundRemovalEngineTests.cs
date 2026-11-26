using System.Reflection;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Infrastructure.AI;
using Microsoft.ML.OnnxRuntime.Tensors;
using Xunit.Abstractions;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class OnnxBackgroundRemovalEngineTests(ITestOutputHelper testOutput)
{
    [Fact]
    public void Input_tensor_does_not_allocate_an_rgb_array_for_every_row()
    {
        const int width = 128;
        const int height = 1024;
        using var image = new MagickImage(MagickColors.Red, width, height);
        using var input = new MemoryStream(image.ToByteArray(MagickFormat.Png));
        var method = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "CreateInputTensor", BindingFlags.NonPublic | BindingFlags.Static)!;
        method.Invoke(null, [input, width, height, CancellationToken.None]);
        input.Position = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();

        var tensor = Assert.IsType<DenseTensor<float>>(
            method.Invoke(null, [input, width, height, CancellationToken.None]));

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var tensorBytes = (long)width * height * 3 * sizeof(float);
        testOutput.WriteLine($"Managed allocation: {allocated} bytes; tensor: {tensorBytes} bytes.");
        Assert.True(allocated < tensorBytes + 128 * 1024,
            $"Expected tensor plus bounded overhead; allocated {allocated}, tensor {tensorBytes} bytes.");
        Assert.Equal((1 - 0.485f) / 0.229f, tensor[0, 0, 1023, 127], 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_size_and_timestamp_replacement_invalidates_the_session(bool samePathImport)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));
        var originalBytes = CreateConstantAlphaModel(0.25f);
        var replacementBytes = CreateConstantAlphaModel(0.25f);
        Assert.Equal(originalBytes.Length, replacementBytes.Length);
        var manifest = CreateManifest(originalBytes);
        using var httpClient = new HttpClient(new ModelContentHandler(originalBytes));
        var manager = new LocalAiModelManager(httpClient, directory, [manifest]);
        using var engine = new OnnxBackgroundRemovalEngine(manager);
        try
        {
            await manager.InstallModelAsync(manifest.ModelId, null, CancellationToken.None);
            var path = await manager.GetModelPathAsync(manifest.ModelId, CancellationToken.None);
            var timestamp = File.GetLastWriteTimeUtc(path);
            Assert.Equal(64, await RunTinyImageAsync(engine));
            var oldSession = GetCachedSession(engine);
            Assert.Equal(64, await RunTinyImageAsync(engine));
            Assert.Same(oldSession, GetCachedSession(engine));

            if (samePathImport)
            {
                await manager.ImportLocalModelAsync(manifest.ModelId, path, null, CancellationToken.None);
            }
            else
            {
                using var replacementClient = new HttpClient(new ModelContentHandler(replacementBytes));
                var replacementManager = new LocalAiModelManager(
                    replacementClient, directory, [CreateManifest(replacementBytes)]);
                await replacementManager.InstallModelAsync(manifest.ModelId, null, CancellationToken.None);
            }

            File.SetLastWriteTimeUtc(path, timestamp);
            Assert.Equal(64, await RunTinyImageAsync(engine));
            Assert.NotSame(oldSession, GetCachedSession(engine));
            await manager.RemoveModelAsync(manifest.ModelId, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(GetCachedSession(engine));
        }
        finally
        {
            engine.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_mutation_waits_for_inference_and_cancelled_queued_inference_releases_no_lease(bool remove)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));
        var bytes = CreateConstantAlphaModel(0.25f);
        var manifest = CreateManifest(bytes);
        using var httpClient = new HttpClient(new ModelContentHandler(bytes));
        var manager = new LocalAiModelManager(httpClient, directory, [manifest]);
        using var engine = new OnnxBackgroundRemovalEngine(manager);
        using var source = new MagickImage(MagickColors.Red, 3, 2);
        using var input = new MemoryStream(source.ToByteArray(MagickFormat.Png));
        using var output = new PausedFlushStream();
        try
        {
            await manager.InstallModelAsync(manifest.ModelId, null, CancellationToken.None);
            var inference = engine.RemoveBackgroundAsync(input, output,
                BackgroundRemovalMode.Automatic, CancellationToken.None);
            await output.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancellation = new CancellationTokenSource();
            using var queuedInput = new MemoryStream(input.ToArray());
            using var queuedOutput = new MemoryStream();
            var queuedInference = engine.RemoveBackgroundAsync(queuedInput, queuedOutput,
                BackgroundRemovalMode.Automatic, cancellation.Token);
            var mutation = remove
                ? manager.RemoveModelAsync(manifest.ModelId, CancellationToken.None)
                : manager.InstallModelAsync(manifest.ModelId, null, CancellationToken.None);
            try
            {
                Assert.False(queuedInference.IsCompleted);
                Assert.False(mutation.IsCompleted);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedInference);
                Assert.False(mutation.IsCompleted);
                Assert.NotNull(GetCachedSession(engine));
            }
            finally
            {
                output.Continue.TrySetResult();
            }

            await inference.WaitAsync(TimeSpan.FromSeconds(5));
            await mutation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(GetCachedSession(engine));
            Assert.Equal(!remove,
                (await manager.GetStatusAsync(manifest.ModelId, CancellationToken.None)).IsInstalled);
            if (!remove) Assert.Equal(64, await RunTinyImageAsync(engine));
        }
        finally
        {
            output.Continue.TrySetResult();
            engine.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Cancelled_active_inference_releases_usage_and_inference_gates()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ImageToolkitTests", Guid.NewGuid().ToString("N"));
        var bytes = CreateConstantAlphaModel(0.25f);
        var manifest = CreateManifest(bytes);
        using var httpClient = new HttpClient(new ModelContentHandler(bytes));
        var manager = new LocalAiModelManager(httpClient, directory, [manifest]);
        using var engine = new OnnxBackgroundRemovalEngine(manager);
        using var source = new MagickImage(MagickColors.Red, 3, 2);
        using var input = new MemoryStream(source.ToByteArray(MagickFormat.Png));
        using var output = new PausedFlushStream();
        using var cancellation = new CancellationTokenSource();
        try
        {
            await manager.InstallModelAsync(manifest.ModelId, null, CancellationToken.None);
            var inference = engine.RemoveBackgroundAsync(input, output,
                BackgroundRemovalMode.Automatic, cancellation.Token);
            await output.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inference);
            await manager.InstallModelAsync(manifest.ModelId, null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(64, await RunTinyImageAsync(engine));
        }
        finally
        {
            output.Continue.TrySetResult();
            engine.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(ColorSpace.Gray)]
    [InlineData(ColorSpace.CMYK)]
    [InlineData(ColorSpace.sRGB)]
    public void Input_tensor_preserves_resize_alpha_compositing_and_color_conversion(ColorSpace colorSpace)
    {
        byte[] rgba =
        [
            10, 20, 30, 0, 40, 50, 60, 128, 70, 80, 90, 255,
            110, 120, 130, 255, 140, 150, 160, 128, 170, 180, 190, 0
        ];
        using var original = new MagickImage(rgba,
            new PixelReadSettings(3, 2, StorageType.Char, PixelMapping.RGBA));
        original.ColorSpace = colorSpace;
        using var input = new MemoryStream(original.ToByteArray(MagickFormat.Miff));
        using var reference = new MagickImage(input);
        reference.Resize(new MagickGeometry(5, 4) { IgnoreAspectRatio = true });
        reference.BackgroundColor = MagickColors.White;
        reference.Alpha(AlphaOption.Remove);
        reference.ColorSpace = ColorSpace.sRGB;
        using var pixels = reference.GetPixels();
        var expected = pixels.ToByteArray(PixelMapping.RGB)!;
        input.Position = 0;

        var tensor = Assert.IsType<DenseTensor<float>>(
            typeof(OnnxBackgroundRemovalEngine).GetMethod(
                "CreateInputTensor", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [input, 5, 4, CancellationToken.None]));

        for (var index = 0; index < 20; index++)
        {
            Assert.Equal((expected[index * 3] / 255f - 0.485f) / 0.229f,
                tensor.Buffer.Span[index], 5);
            Assert.Equal((expected[index * 3 + 1] / 255f - 0.456f) / 0.224f,
                tensor.Buffer.Span[20 + index], 5);
            Assert.Equal((expected[index * 3 + 2] / 255f - 0.406f) / 0.225f,
                tensor.Buffer.Span[40 + index], 5);
        }
    }

    [Fact]
    public void Cpu_session_options_disable_large_memory_reservations()
    {
        var method = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "CreateSessionOptions",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        using var options = Assert.IsType<Microsoft.ML.OnnxRuntime.SessionOptions>(
            method.Invoke(null, null));

        Assert.False(options.EnableCpuMemArena);
        Assert.False(options.EnableMemoryPattern);
        Assert.Equal(
            Microsoft.ML.OnnxRuntime.ExecutionMode.ORT_SEQUENTIAL,
            options.ExecutionMode);
    }

    [Theory]
    [InlineData("Failed to allocate memory for requested buffer of size 4294967296")]
    [InlineData("std::bad_alloc")]
    [InlineData("BFCArena::AllocateRawInternal failed")]
    [InlineData("Memory allocation failed")]
    public void Native_onnx_memory_failures_are_classified(string message)
    {
        var method = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "IsMemoryAllocationFailure",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.True((bool)method.Invoke(null, [message])!);
    }

    [Fact]
    public void Unrelated_onnx_failure_is_not_classified_as_memory_failure()
    {
        var method = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "IsMemoryAllocationFailure",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.False((bool)method.Invoke(null, ["Invalid input shape."])!);
    }

    [Fact]
    public void Mask_postprocessing_preserves_isolated_foreground_detail()
    {
        using var image = new MagickImage(MagickColors.White, 80, 80);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 8, 8 });
        for (var y = 2; y <= 5; y++)
        {
            for (var x = 2; x <= 5; x++)
            {
                tensor[0, 0, y, x] = 1f;
            }
        }

        tensor[0, 0, 0, 0] = 1f;

        ApplyMask(image, tensor);

        var alpha = ReadAlpha(image);
        Assert.InRange(alpha[5 * 80 + 5], 128, 255);
        Assert.InRange(alpha[40 * 80 + 40], 239, 255);
    }

    [Fact]
    public void Mask_postprocessing_preserves_small_foreground_component()
    {
        using var image = new MagickImage(MagickColors.White, 200, 200);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 200, 200 });
        for (var y = 70; y < 130; y++)
        {
            for (var x = 70; x < 130; x++)
            {
                tensor[0, 0, y, x] = 1f;
            }
        }

        tensor[0, 0, 10, 10] = 1f;
        tensor[0, 0, 10, 11] = 1f;
        tensor[0, 0, 11, 10] = 1f;

        ApplyMask(image, tensor);

        var alpha = ReadAlpha(image);
        Assert.InRange(alpha[10 * 200 + 10], 239, 255);
        Assert.InRange(alpha[100 * 200 + 100], 239, 255);
    }

    [Fact]
    public void Mask_postprocessing_preserves_small_transparent_hole()
    {
        using var image = new MagickImage(MagickColors.White, 80, 80);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 8, 8 });
        tensor.Fill(1f);
        for (var y = 0; y < 8; y++)
        {
            tensor[0, 0, y, 0] = 0f;
        }

        tensor[0, 0, 4, 4] = 0f;

        ApplyMask(image, tensor);

        var alpha = ReadAlpha(image);
        Assert.InRange(alpha[45 * 80 + 45], 0, 127);
    }

    [Fact]
    public void Mask_is_stretched_to_non_square_image_bounds()
    {
        using var image = new MagickImage(MagickColors.White, 200, 100);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 320, 320 });
        tensor.Fill(1f);
        for (var y = 0; y < 320; y++)
        {
            for (var x = 0; x < 10; x++)
            {
                tensor[0, 0, y, x] = 0f;
            }
        }

        ApplyMask(image, tensor);

        var alpha = ReadAlpha(image);
        var rightHalfOpaqueRatio = alpha
            .Where((_, index) => index % 200 >= 100)
            .Count(value => value >= 239) / 10_000d;

        Assert.True(
            rightHalfOpaqueRatio >= 0.99,
            $"遮罩未覆盖原图右半区，右半区不透明比例仅为 {rightHalfOpaqueRatio:P2}。");
    }

    [Fact]
    public void Soft_edge_color_is_pulled_toward_nearby_opaque_foreground()
    {
        var rgba = new byte[]
        {
            255, 255, 255, 0,
            255, 255, 255, 128,
            20, 20, 20, 255,
            20, 20, 20, 255,
            20, 20, 20, 255
        };
        using var image = new MagickImage(
            rgba,
            new PixelReadSettings(
                5,
                1,
                StorageType.Char,
                PixelMapping.RGBA));
        var method = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "DecontaminateSoftEdges",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        method.Invoke(null, [image]);

        var result = image.GetPixels().ToByteArray(PixelMapping.RGBA)!;
        Assert.InRange(result[4], 20, 180);
        Assert.Equal(128, result[7]);
        Assert.Equal(20, result[8]);
    }

    [Fact]
    public void Soft_edge_processing_honors_cancellation()
    {
        using var image = new MagickImage(MagickColors.White, 400, 400);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var method = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "DecontaminateSoftEdgesWithCancellation",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var exception = Assert.Throws<TargetInvocationException>(
            () => method.Invoke(null, [image, cancellation.Token]));

        Assert.IsType<OperationCanceledException>(exception.InnerException);
    }

    [Fact]
    public void Soft_edges_keep_pixel_semantics_across_row_block_boundaries()
    {
        const int height = 135;
        var rgba = new byte[3 * height * 4];
        for (var y = 0; y < height; y++)
        {
            var offset = y * 12;
            rgba[offset + 4] = rgba[offset + 5] = rgba[offset + 6] = 255;
            rgba[offset + 7] = 128;
            rgba[offset + 8] = rgba[offset + 9] = rgba[offset + 10] = (byte)(20 + y);
            rgba[offset + 11] = 255;
        }

        using var image = new MagickImage(rgba,
            new PixelReadSettings(3, height, StorageType.Char, PixelMapping.RGBA));
        typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "DecontaminateSoftEdges",
            BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [image]);
        var actual = image.GetPixels().ToByteArray(PixelMapping.RGBA)!;
        for (var y = 0; y < height; y++)
        {
            var strength = Math.Pow(1d - 128 / 255d, 0.7d) * 0.85d;
            var expected = (byte)Math.Round(255 * (1 - strength) + (20 + y) * strength);
            Assert.Equal(expected, actual[y * 12 + 4]);
            Assert.Equal(128, actual[y * 12 + 7]);
            Assert.Equal(20 + y, actual[y * 12 + 8]);
        }
    }

    [Fact]
    public void Input_tensor_resize_keeps_original_image_and_rgb_normalization()
    {
        using var image = new MagickImage(MagickColors.Red, 8, 4);
        using var input = new MemoryStream(image.ToByteArray(MagickFormat.Png));
        var tensor = Assert.IsType<DenseTensor<float>>(
            typeof(OnnxBackgroundRemovalEngine).GetMethod(
                "CreateInputTensor", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [input, 2, 1, CancellationToken.None]));
        Assert.Equal(8u, image.Width);
        Assert.Equal(4u, image.Height);
        Assert.Equal((1 - 0.485f) / 0.229f, tensor[0, 0, 0, 0], 4);
        Assert.Equal(-0.456f / 0.224f, tensor[0, 1, 0, 1], 4);
        Assert.Equal(-0.406f / 0.225f, tensor[0, 2, 0, 1], 4);
    }

    [Fact]
    public void Fully_soft_alpha_matte_is_preserved()
    {
        using var image = new MagickImage(MagickColors.White, 20, 20);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 2, 2 });
        tensor.Fill(0.5f);

        ApplyMask(image, tensor);

        Assert.All(ReadAlpha(image), value => Assert.InRange(value, 126, 129));
    }

    [Fact]
    public void Sigmoid_alpha_is_not_min_max_normalized()
    {
        using var image = new MagickImage(MagickColors.White, 20, 20);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 2, 2 });
        tensor[0, 0, 0, 0] = 0.2f;
        tensor[0, 0, 0, 1] = 0.4f;
        tensor[0, 0, 1, 0] = 0.6f;
        tensor[0, 0, 1, 1] = 0.8f;

        ApplyMask(image, tensor);

        var alpha = ReadAlpha(image);
        Assert.InRange(alpha[5 * 20 + 5], 45, 65);
        Assert.InRange(alpha[5 * 20 + 14], 90, 115);
        Assert.InRange(alpha[14 * 20 + 5], 140, 165);
        Assert.InRange(alpha[14 * 20 + 14], 190, 215);
    }

    [Fact]
    public void Finite_alpha_outside_unit_range_is_clamped_without_sigmoid()
    {
        using var image = new MagickImage(MagickColors.White, 20, 20);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 2, 2 });
        tensor[0, 0, 0, 0] = -0.01f;
        tensor[0, 0, 0, 1] = 0.25f;
        tensor[0, 0, 1, 0] = 0.75f;
        tensor[0, 0, 1, 1] = 1.01f;

        ApplyMask(image, tensor);

        var alpha = ReadAlpha(image);
        Assert.InRange(alpha[0], 0, 1);
        Assert.InRange(alpha[^1], 254, 255);
    }

    [Fact]
    public void Non_finite_alpha_is_rejected()
    {
        using var image = new MagickImage(MagickColors.White, 20, 20);
        var tensor = new DenseTensor<float>(new[] { 1, 1, 2, 2 });
        tensor.Fill(0.5f);
        tensor[0, 0, 1, 1] = float.NaN;

        var exception = Assert.Throws<TargetInvocationException>(
            () => ApplyMask(image, tensor));

        Assert.Contains(
            "NaN 或 Infinity",
            Assert.IsType<InvalidDataException>(exception.InnerException).Message);
    }

    [Fact]
    public void Multi_channel_output_is_rejected()
    {
        using var image = new MagickImage(MagickColors.White, 20, 20);
        var tensor = new DenseTensor<float>(new[] { 1, 2, 2, 2 });
        tensor.Fill(0.5f);

        var exception = Assert.Throws<TargetInvocationException>(
            () => ApplyMask(image, tensor));

        Assert.Contains(
            "[1,1,H,W]",
            Assert.IsType<InvalidDataException>(exception.InnerException).Message);
    }

    [Fact]
    public void Alpha_output_is_preferred_and_ambiguous_outputs_are_rejected()
    {
        Assert.Equal("alpha", ResolveOutputName(["aux", "alpha"]));
        Assert.Equal("mask", ResolveOutputName(["mask"]));

        var exception = Assert.Throws<TargetInvocationException>(
            () => ResolveOutputName(["mask", "detail"]));
        Assert.Contains(
            "无法确定",
            Assert.IsType<InvalidDataException>(exception.InnerException).Message);
    }

    private static void ApplyMask(MagickImage image, DenseTensor<float> tensor)
    {
        var applyMask = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "ApplyMask",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(applyMask);

        applyMask.Invoke(null, [image, tensor]);
    }

    private static string ResolveOutputName(IReadOnlyCollection<string> names)
    {
        var method = typeof(OnnxBackgroundRemovalEngine).GetMethod(
            "ResolveOutputName",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (string)method.Invoke(null, [names])!;
    }

    private static byte[] ReadAlpha(MagickImage image) =>
        image.GetPixels().ToByteArray(PixelMapping.RGBA)!
            .Where((_, index) => index % 4 == 3)
            .ToArray();

    private static object? GetCachedSession(OnnxBackgroundRemovalEngine engine) =>
        typeof(OnnxBackgroundRemovalEngine).GetField("_session",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine);

    private static async Task<byte> RunTinyImageAsync(OnnxBackgroundRemovalEngine engine)
    {
        using var source = new MagickImage(new MagickColor(10, 20, 30, 128), 3, 2);
        using var input = new MemoryStream(source.ToByteArray(MagickFormat.Png));
        using var output = new MemoryStream();
        await engine.RemoveBackgroundAsync(input, output, BackgroundRemovalMode.Automatic, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(input.CanRead);
        Assert.True(output.CanWrite);
        output.Position = 0;
        using var result = new MagickImage(output);
        Assert.Equal(3u, result.Width);
        Assert.Equal(2u, result.Height);
        var rgba = result.GetPixels().ToByteArray(PixelMapping.RGBA)!;
        Assert.Equal(new byte[] { 10, 20, 30 }, rgba[..3]);
        return rgba[3];
    }

    private static AiModelManifest CreateManifest(byte[] bytes) =>
        new(AiModelManifest.HrMattingModelId, "Synthetic constant alpha", new Uri("https://example.invalid/tiny.onnx"),
            "tiny.onnx", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), "test", 2, 2);

    // Minimal ONNX protobuf: one Constant node, float input [1,3,2,2], alpha [1,1,2,2].
    // The entire generated fixture is a few hundred bytes; no production model is accessed.
    private static byte[] CreateConstantAlphaModel(float alpha)
    {
        static byte[] Varint(ulong value)
        {
            var bytes = new List<byte>();
            do
            {
                bytes.Add((byte)((value & 127) | (value >= 128 ? 128UL : 0UL)));
                value >>= 7;
            } while (value != 0);
            return bytes.ToArray();
        }
        static byte[] Number(int field, ulong value) =>
            [.. Varint((ulong)(field << 3)), .. Varint(value)];
        static byte[] Data(int field, byte[] value) =>
            [.. Varint((ulong)((field << 3) | 2)), .. Varint((ulong)value.Length), .. value];
        static byte[] Text(int field, string value) => Data(field, Encoding.UTF8.GetBytes(value));
        static byte[] ValueInfo(string name, int channels) =>
            [.. Text(1, name), .. Data(2, Data(1,
                [.. Number(1, 1), .. Data(2,
                    [.. Data(1, Number(1, 1)), .. Data(1, Number(1, (ulong)channels)),
                     .. Data(1, Number(1, 2)), .. Data(1, Number(1, 2))])]))];
        byte[] tensor =
        [
            .. Number(1, 1), .. Number(1, 1), .. Number(1, 2), .. Number(1, 2),
            .. Number(2, 1), .. Data(9, Enumerable.Range(0, 4).SelectMany(_ => BitConverter.GetBytes(alpha)).ToArray())
        ];
        byte[] attribute = [.. Text(1, "value"), .. Data(5, tensor), .. Number(20, 4)];
        byte[] node = [.. Text(2, "alpha"), .. Text(4, "Constant"), .. Data(5, attribute)];
        byte[] graph =
        [
            .. Data(1, node), .. Text(2, "tiny-constant-alpha"),
            .. Data(11, ValueInfo("input", 3)), .. Data(12, ValueInfo("alpha", 1))
        ];
        return [.. Number(1, 8), .. Data(7, graph), .. Data(8, Number(2, 13))];
    }

    private sealed class ModelContentHandler(byte[] content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
    }

    private sealed class PausedFlushStream : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Continue.Task.WaitAsync(cancellationToken);
        }
    }
}
