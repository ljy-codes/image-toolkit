using System.Text.Json;
using ImageToolkit.Domain.Assistant;

namespace ImageToolkit.Infrastructure.Assistant;

/// <summary>Assistant consent is deliberately separate from portable image-processing configuration.</summary>
public sealed class JsonAssistantPreferencesStore(string directory) : IAssistantPreferencesStore
{
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "assistant-settings.json");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<AssistantPreferences> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
                return new AssistantPreferences();
            if (new FileInfo(_path).Length > 4096)
                throw new InvalidDataException("助手设置文件过大，已保持助手与习惯记录关闭。");
            try
            {
                await using var stream = File.OpenRead(_path);
                return await JsonSerializer.DeserializeAsync<AssistantPreferences>(
                    stream, cancellationToken: cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidDataException("助手设置无效，已保持助手与习惯记录关闭。");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("助手设置损坏，已保持助手与习惯记录关闭。原文件未删除。", exception);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(AssistantPreferences preferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await using (var stream = new FileStream(temporary, FileMode.Create,
                FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, preferences,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_path))
                File.Replace(temporary, _path, null);
            else
                File.Move(temporary, _path);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            finally { _gate.Release(); }
        }
    }
}
