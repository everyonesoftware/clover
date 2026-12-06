namespace Clover.Service;

internal sealed partial class RepositoryEngine
{
    internal static string? CrashFixturePhase { get; set; }

    static partial void PublicationBoundary(string phase)
    {
        if (phase == CrashFixturePhase) Environment.Exit(86);
    }
}