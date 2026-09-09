namespace ImageToolkit.Infrastructure.Assistant.Models;

public static class LocalModelDriveGuard
{
    /// <summary>Queries only the drive root, before any file/attribute access. Injectable for offline tests.</summary>
    public static void EnsureLocalDrive(string path, Func<string, DriveType>? driveTypeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("模型路径不支持网络或设备路径。");
        var root = Path.GetPathRoot(full)!;
        var driveType = driveTypeProvider is null ? new DriveInfo(root).DriveType : driveTypeProvider(root);
        if (driveType == DriveType.Network)
            throw new InvalidDataException("模型路径不支持映射网络驱动器，请选择本机磁盘。");
    }
}
