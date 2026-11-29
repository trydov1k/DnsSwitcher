namespace DnsSwitcher.Core;

public static class CandidateSelection
{
    public static async Task<ResolverResult?> TryInRankOrderAsync(IEnumerable<ResolverResult> ranking,
        Func<ResolverResult, CancellationToken, Task<bool>> verify, CancellationToken cancellation)
    {
        foreach (var candidate in ranking.Where(candidate => candidate.Eligible))
        {
            cancellation.ThrowIfCancellationRequested();
            if (await verify(candidate, cancellation))
                return candidate;
        }

        return null;
    }
}
