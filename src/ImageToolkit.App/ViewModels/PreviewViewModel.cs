using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageToolkit.Application.Preview;
using ImageToolkit.Domain.Models;

namespace ImageToolkit.App.ViewModels;

public sealed partial class PreviewViewModel : ObservableObject
{
    private const int MaximumPreviewWidth = 1400;
    private const int MaximumPreviewHeight = 1000;
    private readonly BuildPreviewUseCase _buildPreview;
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private long _requestVersion;

    public PreviewViewModel(BuildPreviewUseCase buildPreview)
    {
        _buildPreview = buildPreview;
    }

    [ObservableProperty]
    private ImageSource? _originalImage;

    [ObservableProperty]
    private ImageSource? _processedImage;

    [ObservableProperty]
    private string _caption = "选择队列中的图片以查看预览";

    [ObservableProperty]
    private bool _isLoading;

    public async Task UpdateAsync(
        string sourcePath,
        ProcessingRequest request,
        CancellationToken cancellationToken)
    {
        var version = Interlocked.Increment(ref _requestVersion);
        IsLoading = true;
        var lockTaken = false;
        try
        {
            await _renderGate.WaitAsync(cancellationToken);
            lockTaken = true;
            var original = await Task.Run(
                () => LoadBitmap(sourcePath),
                cancellationToken);
            var preview = await _buildPreview.ExecuteAsync(
                sourcePath,
                request,
                MaximumPreviewWidth,
                MaximumPreviewHeight,
                cancellationToken);
            var processed = await Task.Run(
                () => LoadBitmap(preview.Bytes), cancellationToken);
            if (version != Volatile.Read(ref _requestVersion))
            {
                return;
            }

            OriginalImage = original;
            ProcessedImage = processed;
            Caption = $"{preview.Size.Width} × {preview.Size.Height}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (version == Volatile.Read(ref _requestVersion))
            {
                Caption = $"预览失败：{exception.Message}";
            }
        }
        finally
        {
            if (lockTaken)
            {
                _renderGate.Release();
            }

            if (version == Volatile.Read(ref _requestVersion))
            {
                IsLoading = false;
            }
        }
    }

    public void Clear()
    {
        Interlocked.Increment(ref _requestVersion);
        OriginalImage = null;
        ProcessedImage = null;
        Caption = "选择队列中的图片以查看预览";
    }

    private static BitmapImage LoadBitmap(string path)
    {
        if (new FileInfo(path).Length > 314572800)
        {
            throw new InvalidDataException("预览文件超过 300 MiB 限制。");
        }

        using var stream = File.OpenRead(path);
        return LoadBitmap(stream);
    }

    private static BitmapImage LoadBitmap(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return LoadBitmap(stream);
    }

    private static BitmapImage LoadBitmap(Stream stream)
    {
        // Delay pixel loading while inspecting the source dimensions. A width-only
        // hint can enlarge narrow images into arbitrarily tall pixel buffers.
        var decoder = BitmapDecoder.Create(
            stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (width > MaximumPreviewWidth || height > MaximumPreviewHeight)
        {
            if (width / (double)MaximumPreviewWidth >= height / (double)MaximumPreviewHeight)
            {
                bitmap.DecodePixelWidth = MaximumPreviewWidth;
            }
            else
            {
                bitmap.DecodePixelHeight = MaximumPreviewHeight;
            }
        }

        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
