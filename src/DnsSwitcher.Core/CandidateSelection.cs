namespace DnsSwitcher.Core;

public static class CandidateSelection
{
    public static async Task<(ResolverResult? Winner, int Passed)> CheckWithWarpAsync(
        IEnumerable<ResolverResult> ranking, bool keepWinner,
        Func<ResolverResult, CancellationToken, Task<bool>> verify,
        Func<CancellationToken, Task> disconnect, CancellationToken cancellation)
    {
        var passed = 0;
        foreach (var candidate in ranking.Where(candidate => candidate.Eligible))
        {
            cancellation.ThrowIfCancellationRequested();
            if (await verify(candidate, cancellation))
            {
                passed++;
                if (keepWinner)
                    return (candidate, passed);
            }

            await disconnect(cancellation);
        }

        return (null, passed);
    }
}
