using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Clover.Service.Pairing;

internal static partial class PeerQrTests
{
    internal static Task RunAsync(X509Certificate2 host, X509Certificate2 join,
        Func<CancellationToken, Task<(TcpClient, TcpClient)>> connect)
    {
        var now = DateTimeOffset.UtcNow;
        string pin = host.GetCertHashString(HashAlgorithmName.SHA256);
        string secret = new('A', 64);
        string Code(string endpoints, long? expiry = null, string? fingerprint = null) =>
            $"clover-peer-qr-v1:{fingerprint ?? pin}:{expiry ?? now.ToUnixTimeSeconds() + 120}:{secret}:{endpoints}";
        const string valid = "L@192.168.1.10@48553,T@100.64.1.2@48553";
        using var qr = PeerQrInvitation.Parse(Code(valid), now);
        Check(qr.Fingerprint == pin && qr.Endpoints is [{ Mode: PairingMode.Lan } endpoint] && endpoint.Address.Equals(IPAddress.Parse("192.168.1.10")),
            "Mixed invitation must retain the LAN record and no retired record.");
        foreach (var bad in new[] { "", "L@127.0.0.1@1", "L@8.8.8.8@1", "T@192.168.1.1@1", "L@100.64.1.2@1",
            "T@100.100.100.100@1", "L@192.168.01.1@1", "L@192.168.1.1@01", "L@192.168.1.1@65536",
            "T@host@1", "L@192.168.1.1@1,L@192.168.1.1@1", "L@192.168.1.1@1\n" })
            Reject(Code(bad));
        Reject(Code(valid, now.ToUnixTimeSeconds()));
        Reject(Code(valid, now.ToUnixTimeSeconds() + 151));
        Reject(Code(valid, fingerprint: pin.ToLowerInvariant()));
        Console.WriteLine("Peer QR parser passed");
        ScopeRetirement();
        ScopeChangesBetweenPolls();
        return WireAsync(host, join, connect, qr.Endpoints);

        void Reject(string value)
        {
            try { using var result = PeerQrInvitation.Parse(value, now); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted a malformed or expired peer QR");
        }
    }

    private static void ScopeRetirement()
    {
        var offer = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new PairingEndpointException("Fixture scope changed.");
        Check(offer.TrySetException(retired), "The watcher should retire an unclaimed offer");
        try
        {
            // Returning from this admission gate permits the protocol to write QrAccepted.
            PeerQrSession.ClaimOffer(offer, Task.CompletedTask, [], _ => true);
            throw new Exception("The QR admission gate allowed acknowledgment after scope retirement");
        }
        catch (System.Security.Authentication.AuthenticationException)
        {
            Check(ReferenceEquals(offer.Task.Exception?.InnerException, retired), "Retirement must retain its original error");
        }

        var claimed = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PeerQrSession.ClaimOffer(claimed, exchange.Task, [], _ => true);
        Check(!claimed.TrySetException(retired) && ReferenceEquals(claimed.Task.Result, exchange.Task),
            "Retirement must not replace a proof claim or its pending result");
        Console.WriteLine("PASS QR admission rejects acknowledgment after retirement and preserves a winning claim");
    }

    private static void ScopeChangesBetweenPolls()
    {
        PairingEndpoint accepting = new(PairingMode.Lan, "lan", "LAN", new(IPAddress.Parse("192.168.1.10"), 24, 1));
        PairingEndpoint other = new(PairingMode.Lan, "other", "Ethernet", new(IPAddress.Parse("192.168.2.2"), 24, 2));
        PairingEndpoint[] advertised = [accepting, other];
        var offer = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool otherLive = true;
        bool LiveIngress(PairingEndpoint scope) => scope == accepting || (scope == other && otherLive);

        // Model the last watcher poll and freeze it there; exercise only the local
        // valid-proof decision (no peer, frames or timing-dependent delays).
        Check(advertised.All(LiveIngress), "Both advertised listener scopes must start live");
        otherLive = false;
        Check(LiveIngress(accepting) && !offer.Task.IsCompleted,
            "The accepting listener must still be live before the watcher can retire the offer");
        try
        {
            PeerQrSession.ClaimOffer(offer, Task.CompletedTask, advertised, LiveIngress);
            throw new Exception("QR admission allowed acknowledgment after a second advertised listener lost scope between polls");
        }
        catch (PairingEndpointException)
        {
            Check(offer.Task.Exception?.InnerException is PairingEndpointException,
                "The failed claim must retire the entire QR offer with an interface-changed error");
        }
        Console.WriteLine("PASS QR admission retires an offer if another advertised listener loses scope between polls");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}