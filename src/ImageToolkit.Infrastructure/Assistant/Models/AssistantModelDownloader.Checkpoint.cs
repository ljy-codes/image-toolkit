using System.Runtime.InteropServices;
using System.Text.Json;
using ImageToolkit.Domain.Assistant;
using Microsoft.Win32.SafeHandles;

namespace ImageToolkit.Infrastructure.Assistant.Models;

public sealed partial class AssistantModelDownloader
{
    // No migration or discovery of old GUID directories. Only these exact reserved entries belong
    // to the resumable downloader. Metadata never supplies a URL, a local path, or a file name.
    private const string CheckpointDirectoryName = "pending-v1";
    private const string CheckpointMetadataName = "resume.json";

    private Checkpoint? OpenCheckpoint(bool create, CancellationToken token)
    {
        var directory = NormalizeLocalPath(downloadDirectory);
        var pins = new DirectoryPins();
        SafeFileHandle? operationLock = null;
        Checkpoint? checkpoint = null;
        try
        {
            // Missing ancestors are not pinned. Never probe/open a child after an incomplete
            // traversal: an attacker could create the missing entry as a junction in between.
            if (!pins.PinPath(directory, create, token))
            {
                if (create) throw new IOException();
                pins.Dispose();
                return null;
            }
            // A filesystem lock also serializes separate downloader instances/processes. It is
            // removed by Windows on close/crash, and is never followed through a reparse point.
            operationLock = OpenMutableFile(Path.Combine(directory, ".resume.lock"), 4, deleteOnClose: true);
            checkpoint = new Checkpoint(directory, pins, operationLock);
            var exists = checkpoint.SessionPins.PinPath(checkpoint.Session, create: false, token);
            if (create && !exists)
            {
                if (!CreateDirectoryW(checkpoint.Session, IntPtr.Zero)) throw new IOException();
                if (!checkpoint.SessionPins.PinPath(checkpoint.Session, create: false, token))
                    throw new IOException();
                checkpoint.Exists = true;
                try
                {
                    // Initialize once, atomically, before networking. Data length is the offset;
                    // pause flushes the file, so no per-chunk JSON writes or divergent byte counter.
                    using (var output = new FileStream(checkpoint.Metadata + ".tmp", FileMode.CreateNew,
                        FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(output, new CheckpointIdentity(1,
                            AssistantModelDownloadManifest.Revision, manifest.SizeBytes, manifest.Sha256));
                        output.Flush(flushToDisk: true);
                    }
                    File.Move(checkpoint.Metadata + ".tmp", checkpoint.Metadata);
                }
                catch
                {
                    checkpoint.Cleanup();
                    throw;
                }
            }
            else
            {
                checkpoint.Exists = exists;
            }
            return checkpoint;
        }
        catch
        {
            if (checkpoint is not null) checkpoint.Dispose();
            else { operationLock?.Dispose(); pins.Dispose(); }
            throw;
        }
    }

    private async Task<long> ReadCheckpointAsync(Checkpoint checkpoint, CancellationToken token)
    {
        if (!checkpoint.Exists) return 0;
        using var handle = OpenOrdinaryFile(checkpoint.Metadata);
        await using var file = new FileStream(handle, FileAccess.Read, 4096, isAsync: true);
        if (file.Length > 4096) throw new InvalidDataException();
        CheckpointIdentity? identity;
        try { identity = await JsonSerializer.DeserializeAsync<CheckpointIdentity>(file, cancellationToken: token).ConfigureAwait(false); }
        catch (JsonException) { throw new InvalidDataException(); }
        if (identity is null || identity.Format != 1 || identity.Revision != AssistantModelDownloadManifest.Revision ||
            identity.SizeBytes != manifest.SizeBytes || !manifest.Sha256.Equals(identity.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        using var dataHandle = TryOpenOrdinaryFile(checkpoint.File);
        if (dataHandle is null) return 0;
        using var data = new FileStream(dataHandle, FileAccess.Read, 4096, isAsync: true);
        if (data.Length < 0 || data.Length > manifest.SizeBytes) throw new InvalidDataException();
        checkpoint.OwnsData = true;
        return data.Length;
    }

    private sealed record CheckpointIdentity(int Format, string Revision, long SizeBytes, string Sha256);

    private sealed class Checkpoint(string directory, DirectoryPins rootPins, SafeFileHandle operationLock) : IDisposable
    {
        public string Directory { get; } = directory;
        public string Session { get; } = Path.Combine(directory, CheckpointDirectoryName);
        public string File => Path.Combine(Session, AssistantModelDownloadManifest.FileName);
        public string Metadata => Path.Combine(Session, CheckpointMetadataName);
        public DirectoryPins SessionPins { get; } = new();
        public bool Exists { get; set; }
        public bool OwnsData { get; set; }

        public void Cleanup(bool discard = false)
        {
            if (!Exists) return;
            var failed = false;
            // File.Delete removes a link itself, not its target; pinned ancestors cannot be swapped.
            // Never enumerate the directory and never remove unknown names.
            if (discard || OwnsData) Delete(File);
            Delete(Metadata + ".tmp");
            Delete(Metadata);
            SessionPins.Dispose();
            try { System.IO.Directory.Delete(Session, recursive: false); }
            catch (IOException) { failed = true; }
            catch (UnauthorizedAccessException) { failed = true; }
            if (failed) throw new AssistantModelDownloadCleanupException();
            Exists = false;

            void Delete(string path)
            {
                try { System.IO.File.Delete(path); }
                catch (IOException) { failed = true; }
                catch (UnauthorizedAccessException) { failed = true; }
            }
        }

        public void Dispose()
        {
            SessionPins.Dispose();
            operationLock.Dispose();
            rootPins.Dispose();
        }
    }

    private static SafeFileHandle OpenMutableFile(string path, uint disposition, bool deleteOnClose = false)
    {
        var access = 0xC0000000u | (deleteOnClose ? 0x10000u : 0);
        var flags = 0x48200000u | (deleteOnClose ? 0x04000000u : 0);
        var handle = CreateFileW(path, access, 0, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) throw new IOException();
            if ((info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                info.NumberOfLinks != 1) throw new InvalidDataException();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
}
