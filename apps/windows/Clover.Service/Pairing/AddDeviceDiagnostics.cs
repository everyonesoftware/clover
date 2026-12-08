using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Clover.Service.Pairing;

// The copy path stores counts, fixed labels, exception classification and managed method names.
// It never formats a peer, endpoint, displayed detail string or exception message.
internal sealed class AddDeviceDiagnostics
{
    private static readonly string CloverBuild = typeof(AddDeviceDiagnostics).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Unknown";
    private readonly object gate = new();
    private int? eligibleLan, listeningLan;
    private int lanReplies, tailTargets, tailReplies;
    private string tailState = "Checking";
    private bool udpOpen, stopped;
    private PeerDiscoveryMethod methods;
    private string? failure;
    private string? failureStack;

    internal void SetLanBindings(int eligible, int listening)
    {
        lock (gate) if (!stopped) (eligibleLan, listeningLan) = (eligible, listening);
    }

    internal void MarkUdpOpen()
    {
        lock (gate) if (!stopped) udpOpen = true;
    }

    internal void ObserveLan(int replies, PeerDiscoveryMethod observed)
    {
        lock (gate) if (!stopped) { lanReplies = replies; methods |= observed; }
    }


    internal void ObserveTail(bool listening, int targets, int replies)
    {
        lock (gate)
        {
            if (stopped) return;
            (tailState, tailTargets, tailReplies) = (listening ? "Listening" : "Unavailable", targets, replies);
            if (replies > 0) methods |= PeerDiscoveryMethod.Tailscale;
        }
    }

    internal void Stop(string worker, Exception error)
    {
        lock (gate)
        {
            if (stopped || error is OperationCanceledException) return;
            string code = error switch
            {
                SocketException socket => FormattableString.Invariant($"{(int)socket.SocketErrorCode}, {socket.SocketErrorCode}"),
                Win32Exception native => FormattableString.Invariant($"{native.NativeErrorCode}, Win32"),
                _ => $"0x{error.HResult:X8}"
            };
            failure = $"{worker}: {error.GetType().Name} ({code})";
            stopped = true;
            try { failureStack = DescribeStack(error); }
            catch (Exception) { failureStack = "  Not available"; } // A diagnostic must not interrupt session teardown.
        }
    }

    private static string DescribeStack(Exception error)
    {
        var lines = new List<string>();
        Exception? cause = error;
        for (int depth = 0; cause is not null && depth < 3; depth++, cause = cause.InnerException)
        {
            if (depth != 0) lines.Add($"Caused by: {cause.GetType().Name} (0x{cause.HResult:X8})");
            var trace = new StackTrace(cause, fNeedFileInfo: false);
            for (int i = 0; i < Math.Min(trace.FrameCount, 24); i++)
            {
                var frame = trace.GetFrame(i)!;
                var method = frame.GetMethod();
                if (method is null) continue;
                int offset = frame.GetILOffset();
                lines.Add($"  at {method.DeclaringType?.FullName}.{method.Name}" + (offset < 0 ? "" : $" (IL 0x{offset:X})"));
            }
        }
        return lines.Count == 0 ? "  Not available" : string.Join(Environment.NewLine, lines);
    }

    internal string Report()
    {
        lock (gate)
        {
            string lan = eligibleLan is { } eligible
                ? FormattableString.Invariant($"{eligible} eligible binding(s), {listeningLan} listening, {lanReplies} current replies")
                : "Not checked yet";
            string tail = tailState == "Checking" ? tailState : FormattableString.Invariant(
                $"{tailState}, {(tailState == "Listening" ? 1 : 0)} listener(s), {tailTargets} eligible targets, {tailReplies} current replies");
            return string.Join(Environment.NewLine,
                "Clover Add Device diagnostics",
                $"Clover build: {CloverBuild}",
                $"Windows build: {Environment.OSVersion.Version}",
                $"Runtime: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}",
                $"State: {(stopped ? "Before session stopped" : "Current session")}",
                $"LAN: {lan}",
                $"UDP discovery socket: {(udpOpen ? "Open (1)" : "Not reported open (0)")}",
                $"Tailscale: {tail}",
                $"Methods with replies seen: {(methods == PeerDiscoveryMethod.None ? "None yet" : methods)}",
                $"First session failure: {failure ?? "None recorded"}" + (failureStack is null ? "" :
                    $"{Environment.NewLine}Managed stack (no file paths):{Environment.NewLine}{failureStack}"));
        }
    }
}