namespace Clover.Service.Pairing;

internal enum RouteEvidence { NeverVerified, Verified, Unavailable, Rejected, LegacySharingOff }
internal enum PeerPingResult { Complete, NoRoute, ScopeChanged, Rejected, Busy, CompletionTimedOut }
internal sealed record PeerPingPresentation(IReadOnlyList<TimeSpan?> Samples, string Status, bool Running = false, bool Stopping = false,
    ConnectionRoute? Route = null)
{
    internal string RouteLabel => Route is { } path ? $"LAN · {path.Host}:{DeviceOverviewWire.Port}" : "No LAN path selected";
    internal static string Milliseconds(double value) => $"{value:0.0} ms";
    private static string Format(TimeSpan? value) => value is { } reply ? Milliseconds(reply.TotalMilliseconds) : "No reply";
    internal string Latest => Samples.Count == 0 ? "—" : Format(Samples[^1]);
    private double[] Replies => Samples.OfType<TimeSpan>().Select(reply => reply.TotalMilliseconds).ToArray();
    internal string Best => Replies is { Length: > 0 } best ? Milliseconds(best.Min()) : "—";
    internal string Average => Replies is { Length: > 0 } average ? Milliseconds(average.Average()) : "—";
    internal string Unanswered => Samples.Count == 0 ? "—" : $"{(double)Samples.Count(sample => sample is null) / Samples.Count:0%}";
    internal string ChartSummary => "Round trips, oldest to newest: " + (Samples.Count == 0 ? "no samples yet" : string.Join(", ", Samples.Select(Format)));
}
internal sealed record RouteHealth(bool Searching, IReadOnlyDictionary<(PairingMode, string), RouteEvidence> Observed,
    ConnectionRoute? Checking = null, int? RetryInMs = null, ConnectionRoute? Preferred = null)
{
    internal static RouteHealth Empty { get; } = new(false, new Dictionary<(PairingMode, string), RouteEvidence>());
}

internal interface IDeviceOverviewSurface : IDisposable
{
    Task StartAsync(IReadOnlyList<PairedDevice> peers);
    Task<DeviceOverviewReply> RequestAsync(PairedDevice peer, CancellationToken ct);
    Task<DeviceOverviewReply> RecheckAsync(PairedDevice peer, ConnectionRoute? preferred, CancellationToken ct) => RequestAsync(peer, ct);
    void SetVisiblePeer(PairedDevice? peer) { }
    void RetryRoutes(PairedDevice peer) { }
    Task<string?> ChangeIpAsync(PairedDevice peer, string? previous, string? address, CancellationToken ct) =>
        Task.FromResult<string?>("Couldn’t change the saved IP address.");
    Task<PeerPingResult> PingAsync(PairedDevice peer, Action<TimeSpan?> sample, CancellationToken ct, Action<ConnectionRoute>? routeSelected = null) =>
        Task.FromResult(PeerPingResult.NoRoute);
    RouteHealth Health(PairedDevice peer) => RouteHealth.Empty;
    event Action<PairedDevice>? RoutesChanged { add { } remove { } }
    event Action<PairedDevice, ConnectionRoute>? RouteRecovered { add { } remove { } }
    event Action? NetworkChanged { add { } remove { } }
}
