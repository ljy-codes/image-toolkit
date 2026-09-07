using ImageToolkit.App.ViewModels;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.Tests;

public sealed class TargetSizeTests
{
    [Theory]
    [InlineData("M", "1", 1048576)]
    [InlineData("M", "10", 10485760)]
    [InlineData("K", "1", 1024)]
    [InlineData("K", "500", 512000)]
    [InlineData("K", "1024", 1048576)]
    public void Valid_integer_is_converted_to_exact_bytes(string unit, string text, long bytes)
    {
        var settings = new ProcessingSettingsViewModel { TargetSizeUnit = unit, TargetSizeText = text };
        Assert.True(settings.IsTargetSizeValid);
        Assert.Null(settings.TargetSizeError);
        Assert.Equal(bytes, settings.BuildRequest().Compression.TargetBytes);
    }

    [Theory]
    [InlineData("M", "0")]
    [InlineData("M", "11")]
    [InlineData("K", "0")]
    [InlineData("K", "1025")]
    [InlineData("M", "1.0")]
    [InlineData("M", "1.5")]
    [InlineData("K", "1,5")]
    [InlineData("M", "")]
    [InlineData("M", "-1")]
    [InlineData("M", "+1")]
    [InlineData("M", " 1")]
    [InlineData("M", "１")]
    [InlineData("K", "999999999999999999999")]
    [InlineData("G", "1")]
    public void Invalid_draft_is_rejected_and_does_not_overwrite_last_valid_size(string unit, string text)
    {
        var settings = new ProcessingSettingsViewModel { TargetSizeUnit = unit };
        var previous = settings.BuildRequest().Compression.TargetBytes;
        settings.TargetSizeText = text;
        Assert.False(settings.IsTargetSizeValid);
        Assert.NotNull(settings.TargetSizeError);
        Assert.Equal(previous, settings.BuildRequest().Compression.TargetBytes);
        settings.CompressionEnabled = false;
        Assert.False(settings.IsTargetSizeValid);
    }

    [Theory]
    [InlineData("M", "5", "K", "5")]
    [InlineData("K", "500", "M", "10")]
    [InlineData("K", "1024", "M", "10")]
    [InlineData("M", "1", "K", "1")]
    public void Switching_unit_keeps_number_and_clamps_to_new_range(string from, string text, string to, string expected)
    {
        var settings = new ProcessingSettingsViewModel { TargetSizeUnit = from, TargetSizeText = text };
        settings.TargetSizeUnit = to;
        Assert.Equal(expected, settings.TargetSizeText);
        Assert.True(settings.IsTargetSizeValid);
    }

    [Theory]
    [InlineData(512000, "K", "500", false)]
    [InlineData(1048576, "M", "1", false)]
    [InlineData(10485760, "M", "10", false)]
    [InlineData(1572864, "M", "1", true)]
    [InlineData(1536, "K", "1", true)]
    [InlineData(1, "K", "1", true)]
    [InlineData(20971520, "M", "10", true)]
    public void Apply_restores_or_normalizes_legacy_bytes(long bytes, string unit, string text, bool adjusted)
    {
        var settings = new ProcessingSettingsViewModel();
        settings.Apply(ProcessingRequest.Default with
        {
            Compression = ProcessingRequest.Default.Compression with { TargetBytes = bytes }
        });
        Assert.Equal(unit, settings.TargetSizeUnit);
        Assert.Equal(text, settings.TargetSizeText);
        Assert.Equal(adjusted, settings.TargetSizeNormalizationNotice is not null);
        Assert.True(settings.IsTargetSizeValid);
    }

    [Theory]
    [InlineData("123", true)]
    [InlineData("", true)]
    [InlineData("1.5", false)]
    [InlineData("1\n", false)]
    [InlineData("1e2", false)]
    [InlineData("１２", false)]
    [InlineData("-1", false)]
    public void Keyboard_and_paste_filter_accepts_only_ascii_digits(string text, bool expected) =>
        Assert.Equal(expected, ProcessingSettingsViewModel.IsTargetSizeInputAllowed(text));
}
