using System.Globalization;
using System.Text.RegularExpressions;

namespace ImageToolkit.App.Services;

/// <summary>
/// Checks explicit M/K-to-byte assertions only, not general answer correctness.
/// Reject rather than silently rewriting the model's recommendation.
/// </summary>
public static partial class AssistantAnswerValidator
{
    public static bool HasConsistentUnitConversions(string answer)
    {
        // Markdown emphasis is presentation only; do not let it bypass numeric checks.
        foreach (Match match in ByteConversion().Matches(answer.Replace("**", "", StringComparison.Ordinal)))
        {
            if (!decimal.TryParse(match.Groups["amount"].Value.Replace(",", "").Replace("，", ""), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var amount) ||
                !decimal.TryParse(match.Groups["bytes"].Value.Replace(",", "").Replace("，", ""),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                return false;
            var multiplier = match.Groups["unit"].Value.Equals("M", StringComparison.OrdinalIgnoreCase)
                ? 1048576m : 1024m;
            if (amount > decimal.MaxValue / multiplier || amount * multiplier != bytes)
                return false;
        }
        return true;
    }

    [GeneratedRegex(@"(?<amount>\d[\d,，]*(?:\.\d+)?)\s*(?<unit>M|K)\s*(?:[（(=＝]|即|等于)\s*(?<bytes>\d[\d,，]*)\s*(?:B\b|字节)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ByteConversion();
}
