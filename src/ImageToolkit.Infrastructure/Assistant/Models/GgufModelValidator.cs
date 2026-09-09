using System.Text;

namespace ImageToolkit.Infrastructure.Assistant.Models;

/// <summary>Bounded GGUF v3 metadata parser, not a native tensor loader.</summary>
public static class GgufModelValidator
{
    private const long MaximumMetadataBytes = 64 * 1024 * 1024;
    private const ulong MaximumItems = 1_000_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void Validate(Stream stream, long maximumModelBytes, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek || stream.Length < 32 || stream.Length > maximumModelBytes)
            throw new InvalidDataException("模型文件为空、过小或超过容量上限。");
        stream.Position = 0;
        using var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true);
        try
        {
            if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() != 3)
                throw new InvalidDataException("只支持 GGUF v3 模型文件。");
            var tensors = reader.ReadUInt64();
            var metadata = reader.ReadUInt64();
            if (tensors == 0 || tensors > MaximumItems || metadata == 0 || metadata > MaximumItems)
                throw new InvalidDataException("模型头部无效。");
            string? architecture = null;
            for (ulong i = 0; i < metadata; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = ReadString(reader, 1024);
                var type = reader.ReadUInt32();
                if (key == "general.architecture")
                {
                    if (architecture is not null || type != 8)
                        throw new InvalidDataException("模型架构元数据无效。");
                    architecture = ReadString(reader, 128);
                }
                else
                {
                    SkipValue(reader, type, cancellationToken);
                }
                CheckPosition(stream);
            }
            if (architecture != "qwen3")
                throw new InvalidDataException("首版仅支持 Qwen3（非 MoE）GGUF 模型，不支持此架构。");
            if (stream.Position >= stream.Length)
                throw new InvalidDataException("模型缺少权重数据。");
        }
        catch (Exception ex) when (ex is EndOfStreamException or DecoderFallbackException or OverflowException)
        {
            throw new InvalidDataException("GGUF 元数据损坏或不完整。");
        }
    }

    private static string ReadString(BinaryReader reader, int maximumBytes)
    {
        var length = reader.ReadUInt64();
        if (length > (ulong)maximumBytes || length > (ulong)Math.Max(0, reader.BaseStream.Length - reader.BaseStream.Position))
            throw new InvalidDataException("GGUF 字符串长度超出限制。");
        CheckBudget(reader.BaseStream, (long)length);
        var bytes = reader.ReadBytes((int)length);
        if (bytes.Length != (int)length) throw new EndOfStreamException();
        return StrictUtf8.GetString(bytes);
    }

    private static void SkipValue(BinaryReader reader, uint type, CancellationToken token)
    {
        if (type == 8)
        {
            var bytes = reader.ReadUInt64();
            if (bytes > MaximumMetadataBytes) throw new InvalidDataException("GGUF 字符串过长。");
            Skip(reader, (long)bytes);
            return;
        }
        if (type == 9)
        {
            var elementType = reader.ReadUInt32();
            var count = reader.ReadUInt64();
            if (count > MaximumItems || elementType == 9)
                throw new InvalidDataException("GGUF 数组超出限制或格式不受支持。");
            if (elementType == 8)
            {
                for (ulong i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    SkipValue(reader, elementType, token);
                }
            }
            else Skip(reader, checked((long)count * PrimitiveSize(elementType)));
            return;
        }
        Skip(reader, PrimitiveSize(type));
    }

    private static int PrimitiveSize(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => throw new InvalidDataException("GGUF 元数据类型无效。")
    };

    private static void Skip(BinaryReader reader, long count)
    {
        CheckBudget(reader.BaseStream, count);
        reader.BaseStream.Seek(count, SeekOrigin.Current);
    }

    private static void CheckBudget(Stream stream, long count)
    {
        if (count < 0 || count > stream.Length - stream.Position || count > MaximumMetadataBytes - stream.Position)
            throw new InvalidDataException("GGUF 元数据长度超出限制或文件被截断。");
    }

    private static void CheckPosition(Stream stream) => CheckBudget(stream, 0);
}
