using ImageToolkit.App.Services;

namespace ImageToolkit.App.Tests;

public sealed class AssistantAnswerValidatorTests
{
    [Theory]
    [InlineData("建议放宽到10 M（1024000 B）。", false)]
    [InlineData("500 K = 500000 字节", false)]
    [InlineData("10 M（10485760 B）", true)]
    [InlineData("500K（512,000 B）", true)]
    [InlineData("1 K等于1024字节", true)]
    [InlineData("1,000 K = 1,024,000 B", true)]
    [InlineData("500 K = **500000 B**", false)]
    [InlineData("建议1000 K，先预览再人工确认。", true)]
    public void Explicit_byte_conversions_must_match_product_binary_units(string answer, bool expected) =>
        Assert.Equal(expected, AssistantAnswerValidator.HasConsistentUnitConversions(answer));
}
