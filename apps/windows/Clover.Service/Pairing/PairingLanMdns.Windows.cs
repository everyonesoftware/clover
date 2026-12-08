using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;

namespace Clover.Service.Pairing;

internal static class WindowsLanMdns
{
    internal const string ServiceType = "_clover-pair._udp.local.";
    private const uint Pending = 9506; // DNS_REQUEST_PENDING
    private const uint Cancelled = 1223; // ERROR_CANCELLED
    private const int MaxNames = 16;
    private static readonly ConcurrentDictionary<nint, Action<uint, nint>> callbacks = new();
    private static readonly NativeCallback browseCallback = OnBrowse;
    private static readonly NativeCallback instanceCallback = OnInstance;
    private static long nextContext;

    internal static async Task<IReadOnlyList<MdnsHint>> FindAsync(int index, Func<bool> current, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || index <= 0 || !current()) return [];
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = WatchScopeAsync();
        try
        {
            using var browseWindow = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
            browseWindow.CancelAfter(TimeSpan.FromMilliseconds(900));
            var names = await BrowseAsync(index, browseWindow.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (scope.IsCancellationRequested || !current()) return [];
            using var resolveWindow = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
            resolveWindow.CancelAfter(TimeSpan.FromSeconds(3));
            var hints = await Task.WhenAll(names.Select(name => ResolveAsync(index, name, resolveWindow.Token))).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return !scope.IsCancellationRequested && current() ? hints.OfType<MdnsHint>().ToArray() : [];
        }
        finally
        {
            await scope.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }

        async Task WatchScopeAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(350, scope.Token).ConfigureAwait(false);
                    if (current()) continue;
                    await scope.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException) when (scope.IsCancellationRequested) { }
        }
    }

    internal static async Task<IReadOnlyList<string>> BrowseAsync(int index, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || index <= 0 || ct.IsCancellationRequested) return [];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var operation = new Operation((status, data) =>
        {
            if (status == Cancelled) { finished.TrySetResult(); return; }
            if (status != 0 || data == 0) return;
            lock (names)
            {
                for (int i = 0; i < 96 && data != 0; i++)
                {
                    var record = Marshal.PtrToStructure<PtrRecord>(data);
                    data = record.Next;
                    if (record.Type != 12 || !SameName(Text(record.Owner), ServiceType) ||
                        NormalizeInstance(Text(record.Target)) is not { } name) continue;
                    if (record.Ttl == 0) names.Remove(name);
                    else if (names.Count < MaxNames) names.Add(name);
                }
            }
        });
        var request = new QueryRequest(1, (uint)index, ServiceType.TrimEnd('.'), Marshal.GetFunctionPointerForDelegate(browseCallback), operation.Context);
        RequirePending(DnsServiceBrowse(ref request, operation.CancelHandle), "browse");
        try { await finished.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            uint status = DnsServiceBrowseCancel(operation.CancelHandle);
            if (status == 0) await finished.Task.WaitAsync(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
            else if (status != Cancelled) throw DnsError("cancel browse", status);
        }
        lock (names) return names.ToArray();
    }

    internal static async Task<MdnsHint?> ResolveAsync(int index, string name, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || index <= 0 || ct.IsCancellationRequested || NormalizeInstance(name) is not { } query) return null;
        var found = new TaskCompletionSource<MdnsHint?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var operation = new Operation((status, data) =>
        {
            if (status == 0 && data != 0)
            {
                var instance = Marshal.PtrToStructure<Instance>(data);
                // Windows can leave this output field zero despite a scoped request. Only use
                // that address on the requested interface, via Winsock packet-info validation.
                if ((instance.Index == 0 || instance.Index == (uint)index) && instance.IPv4 != 0 && instance.Port == PairingDiscovery.UdpPort &&
                    SameName(Text(instance.Name), query))
                {
                    byte[] ip = new byte[4];
                    Marshal.Copy(instance.IPv4, ip, 0, ip.Length);
                    found.TrySetResult(new(index, new IPAddress(ip), instance.Port));
                    return;
                }
            }

            found.TrySetResult(null);
        });
        var request = new QueryRequest(1, (uint)index, query.TrimEnd('.'), Marshal.GetFunctionPointerForDelegate(instanceCallback), operation.Context);
        if (DnsServiceResolve(ref request, operation.CancelHandle) != Pending) return null;
        try { return await found.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (DnsServiceResolveCancel(operation.CancelHandle) == 0)
            {
                try { await found.Task.WaitAsync(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
            return null;
        }
    }

    internal static async Task AdvertiseAsync(PairingLanScope scope, string label, Func<bool> current, Action ready, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || scope.InterfaceIndex <= 0 || ct.IsCancellationRequested || !current()) return;
        // The instance is ephemeral. Its SRV target is the standard Windows mDNS host.
        // The only TXT attribute is a constant protocol marker.
        uint ip = BitConverter.ToUInt32(scope.Address.GetAddressBytes());
        nint instance = DnsServiceConstructInstance($"{label}.{ServiceType.TrimEnd('.')}", $"{Environment.MachineName}.local", ref ip,
            0, PairingDiscovery.UdpPort, 0, 0, 1, ["v"], ["1"]);
        if (instance == 0) throw new IOException("Windows could not construct a scoped DNS-SD instance.");
        try
        {
            var registered = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = new Operation((status, _) => registered.TrySetResult(status));
            var request = Request(registration.Context);
            RequirePending(DnsServiceRegister(ref request, registration.CancelHandle), "register");
            try
            {
                uint status = await registered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                if (status != 0) throw DnsError("register", status);
                if (!ct.IsCancellationRequested && current())
                {
                    ready();
                    while (current()) await Task.Delay(350, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                if (!registered.Task.IsCompleted) _ = DnsServiceRegisterCancel(registration.CancelHandle);
                // Deregister even if cancellation raced registration completion.
                var removed = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var removal = new Operation((status, _) => removed.TrySetResult(status));
                var deregister = Request(removal.Context);
                RequirePending(DnsServiceDeRegister(ref deregister, 0), "deregister");
                uint result = await removed.Task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                if (result != 0) throw DnsError("deregister", result);
            }
        }
        finally { DnsServiceFreeInstance(instance); }

        RegisterRequest Request(nint context) => new(1, (uint)scope.InterfaceIndex, instance,
            Marshal.GetFunctionPointerForDelegate(instanceCallback), context, 0, 0);
    }

    private static IOException DnsError(string action, uint status) => new($"Windows DNS-SD {action} failed ({status}).");
    private static void RequirePending(uint status, string action) { if (status != Pending) throw DnsError(action, status); }

    private static string? Text(nint pointer) => pointer == 0 ? null : Marshal.PtrToStringUni(pointer);
    private static bool SameName(string? a, string b) => a is not null && a.TrimEnd('.').Equals(b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    private static string? NormalizeInstance(string? name)
    {
        const string suffix = "." + ServiceType;
        if (name is null || name.Length > 100) return null;
        if (!name.EndsWith('.')) name += ".";
        if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var label = name.AsSpan(0, name.Length - suffix.Length);
        if (label.Length is < 1 or > 63) return null;
        foreach (char ch in label)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or ' ')) return null;
        return name;
    }

    // Permanent callbacks and a never-reused opaque context allow a late native callback
    // to free its result without dereferencing retired memory or publishing in a new round.
    private sealed class Operation : IDisposable
    {
        internal nint Context { get; } = checked((nint)Interlocked.Increment(ref nextContext));
        internal nint CancelHandle { get; } = Marshal.AllocHGlobal(IntPtr.Size);
        internal Operation(Action<uint, nint> dispatch)
        {
            Marshal.WriteIntPtr(CancelHandle, 0);
            callbacks.TryAdd(Context, dispatch);
        }
        public void Dispose()
        {
            callbacks.TryRemove(Context, out _);
            Marshal.FreeHGlobal(CancelHandle);
        }
    }

    private static void OnBrowse(uint status, nint context, nint data)
    {
        try { if (callbacks.TryGetValue(context, out var dispatch)) dispatch(status, data); }
        finally { if (data != 0) DnsRecordListFree(data, 1); } // DnsFreeRecordListDeep
    }

    private static void OnInstance(uint status, nint context, nint data)
    {
        try { if (callbacks.TryGetValue(context, out var dispatch)) dispatch(status, data); }
        finally { if (data != 0) DnsServiceFreeInstance(data); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private readonly record struct QueryRequest(uint Version, uint Index, [field: MarshalAs(UnmanagedType.LPWStr)] string Name,
        nint Callback, nint Context);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct RegisterRequest(uint Version, uint Index, nint Instance, nint Callback, nint Context,
        nint Credentials, int UnicastEnabled);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Instance(nint Name, nint Host, nint IPv4, nint IPv6, ushort Port, ushort Priority,
        ushort Weight, uint PropertyCount, nint Keys, nint Values, uint Index);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PtrRecord(nint Next, nint Owner, ushort Type, ushort Length, uint Flags,
        uint Ttl, uint Reserved, nint Target);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void NativeCallback(uint status, nint context, nint data);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceBrowse(ref QueryRequest request, nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceBrowseCancel(nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceResolve(ref QueryRequest request, nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceResolveCancel(nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceRegister(ref RegisterRequest request, nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceRegisterCancel(nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceDeRegister(ref RegisterRequest request, nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint DnsServiceConstructInstance(string name, string host, ref uint ip4, nint ip6, ushort port,
        ushort priority, ushort weight, uint properties,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] keys,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern void DnsServiceFreeInstance(nint instance);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern void DnsRecordListFree(nint data, int type);
}