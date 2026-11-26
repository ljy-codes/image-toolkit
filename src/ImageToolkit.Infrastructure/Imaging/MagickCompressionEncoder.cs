using ImageMagick;
using ImageToolkit.Domain.Enums;
using ImageToolkit.Domain.Models;
using ImageToolkit.Domain.Options;

namespace ImageToolkit.Infrastructure.Imaging;

public sealed class MagickCompressionEncoder
{
    private readonly CompressionSearchService _search = new();
    private readonly ImageResourceBudget _budget;

    public MagickCompressionEncoder(
        ImageResourceBudget? budget = null)
    {
        _budget = budget ?? ImageResourceBudget.Default;
        ImageResourceBudgetConfigurator.EnsureInitialized(_budget);
    }

    public async Task<EncodedImageData> EncodeAsync(
        MagickImage transformed,
        OutputImageFormat format,
        ProcessingRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transformed);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!request.Compression.Enabled)
        {
            return EncodeFinal(
                transformed, format,
                format is OutputImageFormat.Jpeg or OutputImageFormat.Webp ? 92 : null,
                false, false, null, cancellationToken);
        }

        return format switch
        {
            OutputImageFormat.Jpeg => await EncodeLossyAsync(
                transformed,
                format,
                request.Compression.MinimumJpegQuality,
                request,
                cancellationToken).ConfigureAwait(false),
            OutputImageFormat.Webp => await EncodeLossyAsync(
                transformed,
                format,
                request.Compression.MinimumWebpQuality,
                request,
                cancellationToken).ConfigureAwait(false),
            OutputImageFormat.Png => EncodePng(transformed, request, cancellationToken),
            _ => EncodeFinal(transformed, format, null, false, false,
                request.Compression.TargetBytes, cancellationToken)
        };
    }

    private async Task<EncodedImageData> EncodeLossyAsync(
        MagickImage transformed,
        OutputImageFormat format,
        int minimumQuality,
        ProcessingRequest request,
        CancellationToken cancellationToken)
    {
        using var probeStream = TemporaryImageStream.Create();
        var originalSize = CurrentSize(transformed);
        var decision = await SearchAsync(transformed, format, minimumQuality)
            .ConfigureAwait(false);
        var finalSize = originalSize;
        var usedAutomaticResize = false;
        MagickImage? selected = null;

        try
        {
            if (!decision.ReachedTarget &&
                CompressionSearchService.CanAutomaticallyResize(request))
            {
                foreach (var candidate in CompressionSearchService.BuildResizeCandidates(
                             originalSize,
                             request.Compression,
                             _budget.MaxResizeCandidates))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    selected?.Dispose();
                    selected = (MagickImage)transformed.CloneAndMutate(
                        clone => clone.Resize((uint)candidate.Width, (uint)candidate.Height));
                    decision = await SearchAsync(selected, format, minimumQuality)
                        .ConfigureAwait(false);
                    finalSize = candidate;
                    usedAutomaticResize = true;

                    if (decision.ReachedTarget)
                    {
                        break;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return decision.ReachedTarget
                ? EncodeFinal(selected ?? transformed, format, decision.Quality,
                    false, usedAutomaticResize, request.Compression.TargetBytes, cancellationToken)
                : new EncodedImageData(null, decision.SizeBytes, finalSize,
                    decision.Quality, false, usedAutomaticResize, false);
        }
        finally
        {
            selected?.Dispose();
        }

        Task<CompressionDecision> SearchAsync(
            MagickImage image,
            OutputImageFormat outputFormat,
            int quality) =>
            SearchQualityAsync(image, outputFormat, quality);

        async Task<CompressionDecision> SearchQualityAsync(
            MagickImage image,
            OutputImageFormat outputFormat,
            int quality)
        {
            using var probeImage = new MagickImage(image);
            return await _search.FindQualityAsync(
                    quality,
                    95,
                    request.Compression.TargetBytes,
                    candidate =>
                    {
                        probeImage.Quality = (uint)candidate;
                        return Task.FromResult(
                            CountEncodedBytes(
                                probeImage,
                                outputFormat,
                                null,
                                false,
                                probeStream));
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private EncodedImageData EncodePng(
        MagickImage transformed,
        ProcessingRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var probeStream = TemporaryImageStream.Create();
        var originalSize = CurrentSize(transformed);
        var best = ProbePngCandidate(transformed, request, probeStream, cancellationToken);
        var finalSize = originalSize;
        MagickImage? selected = null;
        try
        {
            if (!best.ReachedTarget && CompressionSearchService.CanAutomaticallyResize(request))
                foreach (var candidate in CompressionSearchService.BuildResizeCandidates(
                             originalSize,
                             request.Compression,
                             _budget.MaxResizeCandidates))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    selected?.Dispose();
                    selected = (MagickImage)transformed.CloneAndMutate(
                        clone => clone.Resize((uint)candidate.Width, (uint)candidate.Height));
                    best = ProbePngCandidate(selected, request, probeStream, cancellationToken);
                    finalSize = candidate;
                    if (best.ReachedTarget)
                    {
                        break;
                    }
                }

            cancellationToken.ThrowIfCancellationRequested();
            return best.ReachedTarget
                ? EncodeFinal(selected ?? transformed, OutputImageFormat.Png, null,
                    best.Quantized, selected is not null, request.Compression.TargetBytes, cancellationToken)
                : new EncodedImageData(null, best.Length, finalSize, null,
                    false, selected is not null, best.Quantized);
        }
        finally
        {
            selected?.Dispose();
        }
    }

    private static (bool ReachedTarget, bool Quantized, long Length) ProbePngCandidate(
        MagickImage image,
        ProcessingRequest request,
        Stream probeStream,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var probeImage = new MagickImage(image);
        var lossless = CountEncodedBytes(probeImage, OutputImageFormat.Png, null, false, probeStream);
        if (lossless <= request.Compression.TargetBytes)
        {
            return (true, false, lossless);
        }

        if (!request.Compression.AllowPngQuantization)
        {
            return (false, false, lossless);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var quantized = CountEncodedBytes(probeImage, OutputImageFormat.Png, null, true, probeStream);
        var length = Math.Min(quantized, lossless);
        return (length <= request.Compression.TargetBytes, quantized < lossless, length);
    }

    private static EncodedImageData EncodeFinal(
        MagickImage transformed,
        OutputImageFormat format,
        int? quality,
        bool quantizePng,
        bool usedAutomaticResize,
        long? targetBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = TemporaryImageStream.Create();
        try
        {
            var length = CountEncodedBytes(transformed, format, quality, quantizePng, stream);
            cancellationToken.ThrowIfCancellationRequested();
            var reachedTarget = targetBytes is null || length <= targetBytes;
            if (!reachedTarget)
            {
                stream.Dispose();
            }

            return new EncodedImageData(reachedTarget ? stream : null, length,
                CurrentSize(transformed), quality, reachedTarget, usedAutomaticResize, quantizePng);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static long CountEncodedBytes(
        MagickImage source,
        OutputImageFormat format,
        int? quality,
        bool quantizePng,
        Stream stream)
    {
        // The caller owns a single search clone. Reusing it avoids a full
        // copy-on-write image cache for every quality probe.
        source.Format = ToMagickFormat(format);

        if (quality is not null)
        {
            source.Quality = (uint)quality.Value;
        }

        if (format == OutputImageFormat.Png && quantizePng)
        {
            source.Quantize(new QuantizeSettings
            {
                Colors = 256,
                DitherMethod = DitherMethod.Riemersma
            });
        }

        stream.SetLength(0);
        stream.Position = 0;
        source.Write(stream);
        return stream.Length;
    }

    private static MagickFormat ToMagickFormat(OutputImageFormat format) =>
        format switch
        {
            OutputImageFormat.Jpeg => MagickFormat.Jpeg,
            OutputImageFormat.Png => MagickFormat.Png,
            OutputImageFormat.Webp => MagickFormat.WebP,
            OutputImageFormat.Bmp => MagickFormat.Bmp,
            OutputImageFormat.Tiff => MagickFormat.Tiff,
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };

    private static PixelSize CurrentSize(MagickImage image) =>
        new((int)image.Width, (int)image.Height);
}
