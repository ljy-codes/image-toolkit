using Microsoft.Win32;

namespace ImageToolkit.App.Services;

/// <summary>Separate from image/ONNX pickers; choosing a file never moves or imports it.</summary>
public interface IAssistantFilePicker
{
    Task<string?> PickModelPathAsync();
}

public sealed class AssistantFilePicker : IAssistantFilePicker
{
    public Task<string?> PickModelPathAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择可信来源的本地 GGUF 语言模型",
            Filter = "GGUF 语言模型 (*.gguf)|*.gguf",
            CheckFileExists = true,
            Multiselect = false
        };
        return Task.FromResult(dialog.ShowDialog() == true ? dialog.FileName : null);
    }
}
