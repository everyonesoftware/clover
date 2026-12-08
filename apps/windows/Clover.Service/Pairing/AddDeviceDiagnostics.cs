using System.ComponentModel;
using System.Net.Sockets;
using System.Reflection;

namespace Clover.Service.Pairing;

// The copy path stores only counts, fixed state labels and exception classification.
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
        }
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
                $"State: {(stopped ? "Before session stopped" : "Current session")}",
                $"LAN: {lan}",
                $"UDP discovery socket: {(udpOpen ? "Open (1)" : "Not reported open (0)")}",
                $"Tailscale: {tail}",
                $"Methods with replies seen: {(methods == PeerDiscoveryMethod.None ? "None yet" : methods)}",
                $"First session failure: {failure ?? "None recorded"}");
        }
    }
}