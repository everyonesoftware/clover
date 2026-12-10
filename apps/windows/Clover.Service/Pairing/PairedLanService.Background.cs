namespace Clover.Service.Pairing;

internal sealed partial class PairedLanService
{
    private ForegroundChecks? background;

    internal void SetBackgroundApproval(BackgroundPairingApproval? approval)
    {
        ForegroundChecks? retired;
        lock (foregroundGate)
        {
            retired = background;
            if (ReferenceEquals(retired?.BackgroundApproval, approval)) return;
            Volatile.Write(ref background, approval is null ? null : new(null, approval));
        }
        if (retired is not null)
            using (retired.Life) retired.Life.Cancel();
    }
}

// Only a live authenticated exchange can create a handle. The notification adapter
// never receives the peer identity, code, or callback that makes the local decision.
internal sealed class BackgroundPairingApproval
{
    private static readonly TimeSpan NotificationInterval = TimeSpan.FromSeconds(15);
    private readonly object gate = new();
    private readonly Action<Guid> show, remove;
    private readonly TimeProvider time;
    private Pending? pending;
    private long? lastNotification;

    internal BackgroundPairingApproval(Action<Guid> show, Action<Guid> remove, Action<PairingPeer?, Exception?> settled,
        TimeProvider? time = null)
    {
        this.show = show;
        this.remove = remove;
        this.time = time ?? TimeProvider.System;
        Settled = settled;
    }

    internal Action<PairingPeer?, Exception?> Settled { get; }

    private sealed class Pending(IntroducedCodePresentation presentation, CancellationToken cancellation)
    {
        internal Guid Handle { get; } = Guid.NewGuid();
        internal IntroducedCodePresentation Presentation { get; } = presentation;
        internal CancellationToken Cancellation { get; } = cancellation;
        internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Opened;
    }

    internal async Task<bool> WaitAsync(PairingChallenge challenge, CancellationToken ct, Action requireLive)
    {
        Pending request;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            long now = time.GetTimestamp();
            if (pending is not null || lastNotification is { } last && time.GetElapsedTime(last, now) < NotificationInterval)
                throw new System.Security.Authentication.AuthenticationException("A background pairing request cannot notify right now.");
            pending = request = new(new(challenge, ct, requireLive), ct);
            lastNotification = now;
        }
        try
        {
            show(request.Handle);
            return await request.Decision.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) pending = null;
            remove(request.Handle);
        }
    }

    internal bool IsPending(Guid handle)
    {
        lock (gate) return AwaitingActivation(handle);
    }

    internal void Unavailable(Guid handle)
    {
        lock (gate)
            if (AwaitingActivation(handle)) pending!.Decision.TrySetResult(false);
    }

    private bool AwaitingActivation(Guid handle) => pending is { Opened: false } request && request.Handle == handle &&
        !request.Cancellation.IsCancellationRequested && !request.Decision.Task.IsCompleted;

    internal bool TryOpen(Guid handle, Func<IntroducedCodePresentation, CancellationToken, Task<bool>> confirm)
    {
        Pending request;
        lock (gate)
        {
            if (!AwaitingActivation(handle)) return false;
            request = pending!;
            request.Opened = true;
        }
        _ = ConfirmAsync();
        return true;

        async Task ConfirmAsync()
        {
            try
            {
                request.Presentation.RequireLive();
                request.Decision.TrySetResult(await confirm(request.Presentation, request.Cancellation).ConfigureAwait(false));
            }
            catch { request.Decision.TrySetResult(false); }
        }
    }
}