using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace Clover.Service.Pairing;

[SupportedOSPlatform("windows")]
internal static class PairingTailscaleCli
{
    // Windows pipe names are case-insensitive. Use a different literal from the CLI's
    // default so a missing system socket cannot trigger its per-user dev fallback.
    private const string PipeName = @"ProtectedPrefix\Administrators\TAILSCALE\tailscaled";
    private static readonly Guid GenericVerify = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    internal static async Task<byte[]> ReadAsync(bool selfOnly, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        try
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!Path.IsPathFullyQualified(programFiles) || new DriveInfo(Path.GetPathRoot(programFiles)!).DriveType != DriveType.Fixed)
                throw Unavailable();
            var directory = Path.Combine(programFiles, "Tailscale");
            var file = new FileInfo(Path.Combine(directory, "tailscale.exe"));
            // Reject links and any access grant that can replace these names, alter ACLs or write executable bytes.
            // Holding the verified image open without write/delete sharing also excludes concurrent replacement.
            foreach (var parent in new DirectoryInfo(directory).AncestorsFromRoot())
                CheckProtected(parent, parent.Root.FullName == parent.FullName);
            CheckProtected(file, false);
            using var verified = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!IsSignedByTailscale(file.FullName, verified.SafeFileHandle.DangerousGetHandle())) throw Unavailable();
            using var daemon = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await daemon.ConnectAsync(token).ConfigureAwait(false);
            var daemonImage = new FileInfo(Path.Combine(directory, "tailscaled.exe"));
            CheckProtected(daemonImage, false);
            using var verifiedDaemon = daemonImage.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!IsSignedByTailscale(daemonImage.FullName, verifiedDaemon.SafeFileHandle.DangerousGetHandle()))
                throw new InvalidDataException("Clover couldn’t verify the Tailscale service signature.");
            if (!IsServicePipe(daemon, daemonImage.FullName))
                throw new InvalidDataException("Clover couldn’t verify the installed Tailscale service.");
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(file.FullName)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment.Clear();
            start.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
            start.ArgumentList.Add(@"--socket=\\.\pipe\" + PipeName);
            start.ArgumentList.Add("status");
            start.ArgumentList.Add("--json");
            if (selfOnly) start.ArgumentList.Add("--peers=false");
            using var process = Process.Start(start) ?? throw Unavailable();
            try
            {
                // Start both reads, but never wait for the other pipe if either exceeds its cap.
                var tasks = new List<Task> { ReadBoundedAsync(process.StandardError.BaseStream, 4096, token), process.WaitForExitAsync(token) };
                var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, PairingTailscaleStatus.OutputLimit, token);
                tasks.Add(stdout);
                while (tasks.Count != 0)
                {
                    var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                    tasks.Remove(finished);
                    await finished.ConfigureAwait(false);
                }
                if (process.ExitCode != 0 || !IsServicePipe(daemon, daemonImage.FullName)) throw Unavailable();
                return await stdout.ConfigureAwait(false);
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException or System.Security.Cryptography.CryptographicException)
        { throw new IOException("Clover couldn’t read status from a trusted Tailscale installation.", error); }
    }

    private static IOException Unavailable() => new("Clover couldn’t read status from a trusted Tailscale installation.");

    private static bool IsServicePipe(NamedPipeClientStream pipe, string image)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid == 0) throw new Win32Exception();
        uint servicePid;
        nint manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
        if (manager == 0) throw new Win32Exception();
        try
        {
            nint service = OpenService(manager, "Tailscale", 5); // SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS
            if (service == 0) throw new Win32Exception();
            try
            {
                if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _)) throw new Win32Exception();
                if (status.Type != 0x10 || status.State != 4 || status.Process == 0) return false;
                if (!HasInstalledServiceConfig(service, image)) throw new InvalidDataException("The installed Tailscale service configuration did not match.");
                servicePid = status.Process;
            }
            finally { _ = CloseServiceHandle(service); }
        }
        finally { _ = CloseServiceHandle(manager); }
        if (pid == servicePid) return true;
        // The Windows service supervises a same-image child which owns LocalAPI.
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return false;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref entry)) return false;
        do
        {
            if (entry.Id == pid) return entry.Parent == servicePid && string.Equals(entry.Exe, "tailscaled.exe", StringComparison.OrdinalIgnoreCase);
        } while (Process32Next(snapshot, ref entry));
        return false;
    }

    private static bool HasInstalledServiceConfig(nint service, string image)
    {
        const int max = 8192; // Documented maximum QUERY_SERVICE_CONFIG buffer.
        nint buffer = Marshal.AllocHGlobal(max);
        try
        {
            if (!QueryServiceConfig(service, buffer, max, out _)) throw new Win32Exception();
            var config = Marshal.PtrToStructure<ServiceConfig>(buffer);
            var command = Marshal.PtrToStringUni(config.Image);
            return config.Type == 0x10 && string.Equals(Marshal.PtrToStringUni(config.StartName), "LocalSystem", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(command, $"\"{image}\"", StringComparison.OrdinalIgnoreCase) ||
                 (image.IndexOf(' ') < 0 && string.Equals(command, image, StringComparison.OrdinalIgnoreCase)));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        internal uint Type, Startup, ErrorControl;
        internal nint Image, LoadOrderGroup;
        internal uint Tag;
        internal nint Dependencies, StartName, DisplayName;
    }
    [StructLayout(LayoutKind.Sequential, Size = 36)]
    private struct ServiceStatus
    {
        internal uint Type, State, Controls, Exit, ServiceExit, Checkpoint, Wait, Process, Flags;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size, Usage, Id;
        internal nuint Heap;
        internal uint Module, Threads, Parent;
        internal int Priority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Exe;
    }
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint process);

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenService(nint manager, string name, uint access);
    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfig(nint service, nint buffer, int size, out int needed);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(nint service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint handle);

    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken token)
    {
        var buffer = new byte[8192];
        using var output = new MemoryStream();
        int bytes;
        while ((bytes = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit + 1 - (int)output.Length)), token)
            .ConfigureAwait(false)) != 0)
        {
            if (output.Length + bytes > limit) throw Unavailable();
            output.Write(buffer, 0, bytes);
        }
        return output.ToArray();
    }

    private static IEnumerable<DirectoryInfo> AncestorsFromRoot(this DirectoryInfo dir)
    {
        var path = new Stack<DirectoryInfo>();
        for (DirectoryInfo? directory = dir; directory is not null; directory = directory.Parent) path.Push(directory);
        return path;
    }

    private static void CheckProtected(FileSystemInfo path, bool root)
    {
        if ((path.Attributes & FileAttributes.ReparsePoint) != 0) throw Unavailable();
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        var acl = path is DirectoryInfo directory ? (FileSystemSecurity)directory.GetAccessControl(sections) : ((FileInfo)path).GetAccessControl(sections);
        var sd = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (sd.Owner is not { } owner || !TrustedOwner(owner) || sd.DiscretionaryAcl is not { } dacl) throw Unavailable();
        foreach (GenericAce ace in dacl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (ace is CommonAce { AceQualifier: AceQualifier.AccessDenied }) continue;
            if (ace is not CommonAce { AceQualifier: AceQualifier.AccessAllowed, IsCallback: false } rule) throw Unavailable();
            // Adding siblings below the volume root cannot replace the pre-existing, protected Program Files entry.
            const uint genericWriteOrAll = 0x50000000;
            uint rights = (uint)(FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
            if (root) rights &= ~(uint)(FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories);
            if (((uint)rule.AccessMask & (genericWriteOrAll | rights)) != 0 && !TrustedOwner(rule.SecurityIdentifier)) throw Unavailable();
        }
    }

    private static bool TrustedOwner(SecurityIdentifier sid) => sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller

    private static bool IsSignedByTailscale(string path, nint handle)
    {
        nint name = Marshal.StringToCoTaskMemUni(path);
        nint file = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        var trust = new TrustData
        {
            Size = Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1, File = file, Action = 1,
            // Cache-only retrieval, no online certificate/CRL network traffic from the scanner.
            Flags = 0x1000
        };
        var action = GenericVerify;
        try
        {
            Marshal.StructureToPtr(new TrustFile(Marshal.SizeOf<TrustFile>(), name, handle, 0), file, false);
            if (WinVerifyTrust(-1, ref action, ref trust) != 0 || trust.State == 0) return false;
            var data = WTHelperProvDataFromStateData(trust.State);
            if (data == 0) return false;
            var signer = WTHelperGetProvSignerFromChain(data, 0, false, 0);
            if (signer == 0) return false;
            var cert = WTHelperGetProvCertFromChain(signer, 0);
            if (cert == 0) return false;
            nint context = Marshal.ReadIntPtr(cert, IntPtr.Size); // CRYPT_PROVIDER_CERT: cbStruct then PCCERT_CONTEXT.
            if (context == 0) return false;
            using var certificate = new X509Certificate2(context);
            return certificate.GetNameInfo(X509NameType.SimpleName, false) == "Tailscale Inc." &&
                certificate.SubjectName.Decode(X500DistinguishedNameFlags.UseNewLines).Split('\n').Any(line => line.Trim() == "O=Tailscale Inc.");
        }
        finally
        {
            trust.Action = 2;
            if (trust.State != 0) _ = WinVerifyTrust(-1, ref action, ref trust);
            Marshal.FreeHGlobal(file);
            Marshal.FreeCoTaskMem(name);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct TrustFile(int Size, nint Path, nint File, nint KnownSubject);
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal int Size;
        internal nint Policy, Sip;
        internal int Ui, Revocation, Choice;
        internal nint File;
        internal int Action;
        internal nint State, Url;
        internal int Flags, Context;
        internal nint SignatureSettings;
    }
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint hwnd, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint data, uint index, [MarshalAs(UnmanagedType.Bool)] bool counter, uint counterIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint index);
}
