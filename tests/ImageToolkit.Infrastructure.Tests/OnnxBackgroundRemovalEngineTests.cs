using System.Reflection;
using ImageMagick;
using ImageToolkit.Infrastructure.AI;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class OnnxBackgroundRemovalEngineTests
{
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
        var tensor = Assert.IsType<DenseTensor<float>>(
            typeof(OnnxBackgroundRemovalEngine).GetMethod(
                "CreateInputTensor", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [image, 2, 1, CancellationToken.None]));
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
}
