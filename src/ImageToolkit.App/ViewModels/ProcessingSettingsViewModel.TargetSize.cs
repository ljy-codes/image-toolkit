using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ImageToolkit.App.ViewModels;

public sealed partial class ProcessingSettingsViewModel
{
    private long _lastValidTargetBytes = 1024 * 1024;

    public IReadOnlyList<string> TargetSizeUnits { get; } = ["M", "K"];

    private string _targetSizeText = "1";

    private string _targetSizeUnit = "M";

    public string TargetSizeText
    {
        get => _targetSizeText;
        set
        {
            if (_targetSizeText == value) return;
            _targetSizeText = value;
            RefreshTargetSize();
            OnPropertyChanged();
        }
    }

    public string TargetSizeUnit
    {
        get => _targetSizeUnit;
        set
        {
            if (_targetSizeUnit == value) return;
            _targetSizeUnit = value;
            if (value is "M" or "K" &&
                int.TryParse(TargetSizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                _targetSizeText = Math.Clamp(number, 1, value == "K" ? 1024 : 10)
                    .ToString(CultureInfo.InvariantCulture);
            }

            RefreshTargetSize();
            OnPropertyChanged(nameof(TargetSizeText));
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private string? _targetSizeNormalizationNotice;

    public string TargetSizeRangeHint =>
        TargetSizeUnit == "K" ? "整数范围：1–1024 K；1M = 1024K" : "整数范围：1–10 M；1M = 1024K";

    public string? TargetSizeError => TryGetTargetSize(out _)
        ? null
        : $"请输入范围内的整数：{(TargetSizeUnit == "K" ? "K 为 1–1024" : "M 为 1–10")}，不允许小数。";

    public bool IsTargetSizeValid => TryGetTargetSize(out _);

    // Empty text is allowed while editing; range validation still blocks processing.
    public static bool IsTargetSizeInputAllowed(string text) =>
        text.All(character => character is >= '0' and <= '9');

    private bool TryGetTargetSize(out int value)
    {
        value = 0;
        return TargetSizeUnit is "M" or "K" &&
            !string.IsNullOrEmpty(TargetSizeText) &&
            IsTargetSizeInputAllowed(TargetSizeText) &&
            int.TryParse(TargetSizeText, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value >= 1 && value <= (TargetSizeUnit == "K" ? 1024 : 10);
    }

    private void RefreshTargetSize()
    {
        if (TryGetTargetSize(out var value))
        {
            _lastValidTargetBytes = value * (TargetSizeUnit == "K" ? 1024L : 1024L * 1024);
        }

        TargetSizeNormalizationNotice = null;
        OnPropertyChanged(nameof(TargetSizeRangeHint));
        OnPropertyChanged(nameof(TargetSizeError));
        OnPropertyChanged(nameof(IsTargetSizeValid));
    }

    private void ApplyTargetSize(long bytes)
    {
        _targetSizeUnit = bytes < 1024 * 1024 ? "K" : "M";
        var multiplier = _targetSizeUnit == "K" ? 1024L : 1024L * 1024;
        var value = Math.Clamp(bytes / multiplier, 1, _targetSizeUnit == "K" ? 1024 : 10);
        _targetSizeText = value.ToString(CultureInfo.InvariantCulture);
        _lastValidTargetBytes = value * multiplier;
        TargetSizeNormalizationNotice = bytes == _lastValidTargetBytes
            ? null
            : $"原目标大小 {bytes} 字节不符合整数范围，已调整为 {_targetSizeText}{_targetSizeUnit}。";
        OnPropertyChanged(nameof(TargetSizeUnit));
        OnPropertyChanged(nameof(TargetSizeText));
        OnPropertyChanged(nameof(TargetSizeRangeHint));
        OnPropertyChanged(nameof(TargetSizeError));
        OnPropertyChanged(nameof(IsTargetSizeValid));
    }
}
