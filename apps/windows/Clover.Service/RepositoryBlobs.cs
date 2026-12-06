using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Clover.Service;

internal sealed partial class RepositoryEngine
{
    private static (string Hash, long Length) Ingest(string root, string source)
    {
        using var input = OpenRegularFile(source);
        string stage = Path.Combine(root, "staging", Id());
        bool ownsStage = false;
        try
        {
            (string Hash, long Length) blob;
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStage = true;
                blob = HashContent(input, output);
                output.Flush(flushToDisk: true);
            }
            PublicationBoundary("staged");
            string directory = Path.Combine(root, "blobs");
            string destination = Path.Combine(directory, blob.Hash);
            if (BlobExists(destination)) VerifyBlob(destination, blob.Hash, blob.Length);
            else
            {
                if (OperatingSystem.IsWindows())
                {
                    if (!MoveFileEx(stage, destination, 0x8 /* MOVEFILE_WRITE_THROUGH */))
                        throw new IOException("Could not publish repository blob", new Win32Exception(Marshal.GetLastPInvokeError()));
                }
                else
                {
                    // A no-clobber link publishes the complete inode atomically and
                    // fails across file systems instead of falling back to a copy.
                    if (Link(stage, destination) != 0)
                        throw new IOException("Could not publish repository blob", new Win32Exception(Marshal.GetLastPInvokeError()));
                    File.Delete(stage);
                    SyncDirectory(directory);
                }
                ownsStage = false;
            }
            PublicationBoundary("published");
            return blob;
        }
        finally
        {
            if (ownsStage)
            {
                try { File.Delete(stage); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static bool BlobExists(string path)
    {
        // Unlike File.Exists, access errors are not treated as an absent blob.
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static FileStream OpenRegularFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw Failure("InvalidArgument", "source must be a regular file");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (file.CanSeek) return file;
        file.Dispose();
        throw Failure("InvalidArgument", "source must be a regular file");
    }

    private static (string Hash, long Length) HashContent(Stream input, Stream? output = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long total = 0;
        for (int n; (n = input.Read(buffer)) != 0;)
        {
            hash.AppendData(buffer.AsSpan(0, n));
            output?.Write(buffer, 0, n);
            total = checked(total + n);
        }
        return (Convert.ToHexStringLower(hash.GetHashAndReset()), total);
    }

    private static void VerifyBlob(string path, string sha, long length)
    {
        (string Hash, long Length) actual;
        try
        {
            using var file = OpenRegularFile(path);
            actual = HashContent(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or RepositoryError)
        { throw Failure("IntegrityError", "blob unavailable: " + error.Message); }
        if (actual.Hash != sha || actual.Length != length)
            throw Failure("IntegrityError", "blob hash or length mismatch");
    }

    private static void SyncDirectory(string path)
    {
        // Portable harness: persist the Unix directory entry as well as staged bytes.
        int fd = OpenDirectory(path, 0 /* O_RDONLY */);
        if (fd < 0) throw new IOException("Could not open blob directory for sync", new Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            if (Fsync(fd) != 0) throw new IOException("Could not sync blob directory", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally { _ = Close(fd); }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existing, string destination, uint flags);
    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Link(string existing, string destination);
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenDirectory(string path, int flags);
    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int fd);
    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
