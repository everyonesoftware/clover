namespace Storage.Service.Pairing;

internal enum RouteVerification { NotOffered, Unavailable, AuthenticationRejected, Verified }

internal sealed record PairingRouteOutcome(int Saved, int Attempted, bool Completed,
    RouteVerification Lan = RouteVerification.NotOffered, RouteVerification Tailscale = RouteVerification.NotOffered);