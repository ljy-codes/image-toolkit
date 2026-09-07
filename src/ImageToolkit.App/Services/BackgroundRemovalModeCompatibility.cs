using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.Services;

public static class BackgroundRemovalModeCompatibility
{
    public static BackgroundRemovalMode Normalize(BackgroundRemovalMode mode) =>
        mode switch
        {
            BackgroundRemovalMode.Automatic or
            BackgroundRemovalMode.Portrait or
            BackgroundRemovalMode.GeneralObject =>
                BackgroundRemovalMode.Automatic,
            _ => BackgroundRemovalMode.Disabled
        };

    public static ProcessingRequest Normalize(ProcessingRequest request)
    {
        var options = request.AiBackgroundRemoval;
        return request with
        {
            AiBackgroundRemoval = options is null
                ? ProcessingRequest.Default.AiBackgroundRemoval
                : options with { Mode = Normalize(options.Mode) }
        };
    }
}
