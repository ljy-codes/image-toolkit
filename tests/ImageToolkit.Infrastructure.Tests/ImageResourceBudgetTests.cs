using ImageToolkit.Domain.Options;
using ImageToolkit.Infrastructure.Imaging;
using ImageMagick.Factories;

namespace ImageToolkit.Infrastructure.Tests;

public sealed class ImageResourceBudgetTests
{
    [Fact]
    public void Native_limits_bound_threads_image_lists_and_profile_sizes()
    {
        ImageResourceBudgetConfigurator.Apply(ImageResourceBudget.Default);
        var limits = new MagickFactory().ResourceLimits;
        Assert.InRange(limits.Thread, 1UL, 2UL);
        Assert.InRange(limits.ListLength, 2UL, 64UL);
        Assert.InRange(limits.MaxProfileSize, 1UL, 16UL * 1024 * 1024);
    }

    [Fact]
    public void Accepts_dimensions_inside_budget()
    {
        var budget = ImageResourceBudget.Default with
        {
            MaxWidth = 100,
            MaxHeight = 100,
            MaxPixels = 10_000
        };

        budget.ValidateDimensions(100, 100, "测试");
    }

    [Fact]
    public void Rejects_dimensions_above_pixel_budget()
    {
        var budget = ImageResourceBudget.Default with { MaxPixels = 100 };

        var exception = Assert.Throws<InvalidDataException>(
            () =>
            {
                budget.ValidateDimensions(11, 10, "导入");
            });

        Assert.Contains("像素数", exception.Message);
        Assert.Contains("110", exception.Message);
    }

    [Fact]
    public void Rejects_ai_tensor_above_element_budget()
    {
        var budget = ImageResourceBudget.Default with
        {
            MaxAiTensorElements = 100
        };

        var exception = Assert.Throws<InvalidDataException>(
            () =>
            {
                budget.ValidateTensor(11, 10, "AI");
            });

        Assert.Contains("张量", exception.Message);
        Assert.Contains("330", exception.Message);
    }
}
