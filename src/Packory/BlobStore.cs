using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Packory;

public class BlobStore
{
    private readonly string _root;
    private readonly long _capacity;
    private readonly bool _filesystemProvider;
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    public BlobStore(Settings settings)
    {
        _root = Path.Combine(Path.GetFullPath(settings.DataDirectory), "blobs");
        _capacity = settings.MaxBlobStorageBytes;
        _filesystemProvider = settings.BlobProvider == "filesystem";
        Directory.CreateDirectory(_root);
    }

    internal bool IsFilesystemAvailable()
    {
        if (!Directory.Exists(_root))
            return false;
        if (!OperatingSystem.IsLinux())
            return true;
        try
        {
            try
            {
                // Check effective write and directory search access without creating a health probe file.
                if (CheckAccess(CurrentWorkingDirectory, _root, WriteAndSearchAccess, UseEffectiveIdentities) != 0)
                    return false;

                // The blob directory can be a separate mount from the database.
                if (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
                {
                    return StatVfs(_root, out var stats) == 0 &&
                           (stats.MountFlags & ReadOnlyMountFlag) == 0 &&
                           stats.AvailableBlocks > 0 &&
                           (stats.TotalInodes is 0 or ulong.MaxValue || stats.AvailableInodes > 0);
                }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                // Preserve the byte check on Linux runtimes without these libc entry points.
            }

            return new DriveInfo(_root).AvailableFreeSpace > 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private const int CurrentWorkingDirectory = -100; // AT_FDCWD
    private const int WriteAndSearchAccess = 2 | 1; // W_OK | X_OK
    private const int UseEffectiveIdentities = 0x200; // AT_EACCESS
    private const ulong ReadOnlyMountFlag = 1; // ST_RDONLY

    [DllImport("libc", EntryPoint = "faccessat")]
    private static extern int CheckAccess(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int mode, int flags);

    // glibc and musl Linux x64/arm64 statvfs layout. Only fields used by readiness are mapped.
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct LinuxFilesystemStats
    {
        [FieldOffset(32)] public ulong AvailableBlocks;
        [FieldOffset(40)] public ulong TotalInodes;
        [FieldOffset(56)] public ulong AvailableInodes;
        [FieldOffset(72)] public ulong MountFlags;
    }

    [DllImport("libc", EntryPoint = "statvfs")]
    private static extern int StatVfs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out LinuxFilesystemStats stats);

    private long UsedBytes() => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
        .Where(file => !Path.GetFileName(file).StartsWith(".upload-", StringComparison.Ordinal) &&
                       !Path.GetFileName(file).StartsWith(".meta-", StringComparison.Ordinal))
        .Sum(file => new FileInfo(file).Length);

    private async Task PublishWithCapacityAsync(string temporary, string destination,
        bool overwrite, CancellationToken cancellationToken)
    {
        if (_capacity == 0)
        {
            File.Move(temporary, destination, overwrite);
            return;
        }
        await _publishGate.WaitAsync(cancellationToken);
        try
        {
            var incoming = new FileInfo(temporary).Length;
            var previous = overwrite && File.Exists(destination) ? new FileInfo(destination).Length : 0L;
            var currentlyUsed = UsedBytes();
            if (incoming > _capacity || currentlyUsed - previous > _capacity - incoming)
                throw new StorageQuotaExceededException();
            File.Move(temporary, destination, overwrite);
        }
        finally { _publishGate.Release(); }
    }

    /// <summary>Discard only recomputable mutable mirror metadata, never hosted blobs.</summary>
    public virtual int EvictMutableMetadata()
    {
        var removed = 0;
        foreach (var segment in new[] { "npm-metadata", "nuget-registration" })
        {
            var directory = Path.Combine(_root, segment);
            if (!Directory.Exists(directory)) continue;
            foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories))
            {
                File.Delete(path);
                removed++;
            }
        }
        return removed;
    }

    protected string PathFor(string key)
    {
        var pieces = key.Split('/');
        if (pieces.Length == 0 || pieces.Any(x => x.Length is 0 or > 255 ||
            x is "." or ".." || x.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+'))))
            throw new ArgumentException("Invalid blob key", nameof(key));
        return Path.Combine(_root, Path.Combine(pieces));
    }

    public virtual bool Contains(string key) => Existing(key) is not null;

    public virtual Task<bool> ContainsAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Contains(key));
    }

    protected void DeleteCached(string key)
    {
        var path = PathFor(key);
        if (File.Exists(path)) File.Delete(path);
    }

    public virtual string? Existing(string key)
    {
        var path = PathFor(key);
        return File.Exists(path) ? path : null;
    }

    public virtual Task<string?> ExistingAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Existing(key));
    }

    public virtual Task<bool> PutAsync(string key, Stream input, long maxBytes, CancellationToken ct) =>
        WriteAsync(key, input, maxBytes, overwrite: false, ct);

    public virtual async Task ReplaceAsync(string key, Stream input, long maxBytes, CancellationToken ct) =>
        await WriteAsync(key, input, maxBytes, overwrite: true, ct);

    private async Task<bool> WriteAsync(string key, Stream input, long maxBytes, bool overwrite, CancellationToken ct)
    {
        var path = PathFor(key);
        var stage = overwrite ? "meta" : "upload";
        var tmp = Path.Combine(_root, $".{stage}-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var writer = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    long total = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                    {
                        total += read;
                        if (total > maxBytes) throw new PayloadTooLargeException();
                        await writer.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    await writer.FlushAsync(ct);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            try { await PublishWithCapacityAsync(tmp, path, overwrite, ct); return true; }
            catch (IOException error) when (!overwrite && !IsCapacityFailure(error) && File.Exists(path)) { return false; }
        }
        catch (IOException error) when (IsCapacityFailure(error))
        { throw new StorageQuotaExceededException(error); }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // .NET uses native errno on Linux and HRESULT_FROM_WIN32 on Windows.
    private bool IsCapacityFailure(IOException error) => _filesystemProvider &&
        ((OperatingSystem.IsLinux() && error.HResult is 28 or 122) || // ENOSPC, EDQUOT
         (OperatingSystem.IsWindows() && unchecked((uint)error.HResult) is 0x80070070 or 0x80070027)); // disk full

    public static async Task<byte[]> ReadBoundedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new PayloadTooLargeException();
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        return buffer.ToArray();
    }

    public static string Sha512Base64(byte[] data) => Convert.ToBase64String(SHA512.HashData(data));
}

public sealed class PayloadTooLargeException : Exception { }
public sealed class StorageQuotaExceededException : Exception
{
    public StorageQuotaExceededException() { }

    public StorageQuotaExceededException(IOException cause) : base("Blob filesystem capacity exceeded.", cause) { }
}
