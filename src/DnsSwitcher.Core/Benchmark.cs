using System.Net;

namespace DnsSwitcher.Core;

public sealed record DnsAttempt(IPAddress[] Addresses, double Milliseconds, string? Error)
{
    public bool Succeeded => Addresses.Length != 0;
}

public sealed record SiteResult(string Domain, IReadOnlyList<DnsAttempt> Attempts, string? Error)
{
    public bool Succeeded => Error is null && Attempts.Any(attempt => attempt.Succeeded);
}

public sealed record ResolverResult(Resolver Resolver, Uri? Template, int Position, IReadOnlyList<SiteResult> Sites)
{
    public bool Eligible => Sites.All(site => site.Succeeded);
    public int Attempts => Sites.Sum(site => site.Attempts.Count);
    public int Successful => Sites.Sum(site => site.Attempts.Count(attempt => attempt.Succeeded));

    public double Median
    {
        get
        {
            var times = Sites.SelectMany(site => site.Attempts)
                .Where(attempt => attempt.Succeeded).Select(attempt => attempt.Milliseconds).Order().ToArray();
            if (times.Length == 0)
                return double.PositiveInfinity;
            return (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2;
        }
    }
}

public interface INetworkProbe
{
    Task<DnsAttempt> ResolveAsync(Resolver resolver, Uri? template, string domain, CancellationToken cancellation);
    Task<string?> CheckSiteAsync(Resolver resolver, Uri? template, string domain,
        IReadOnlyList<IPAddress> addresses, CancellationToken cancellation);
}

public sealed class Benchmark(INetworkProbe probe)
{
    public async Task<ResolverResult[]> RunAsync(Resolver[] resolvers, string[] domains, bool useDoh,
        CancellationToken cancellation, bool dnsOnly = false)
    {
        var results = new ResolverResult[resolvers.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, resolvers.Length), new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellation
        }, async (index, token) =>
        {
            var resolver = resolvers[index];
            var template = resolver.EffectiveTemplate(useDoh);
            var sites = new List<SiteResult>();
            foreach (var domain in domains)
            {
                var attempts = new List<DnsAttempt>();
                for (var attempt = 0; attempt < 3; attempt++)
                    attempts.Add(await probe.ResolveAsync(resolver, template, domain, token));

                var addresses = attempts.SelectMany(attempt => attempt.Addresses).Distinct().ToArray();
                var error = addresses.Length == 0 ? "Нет IPv4-ответа DNS."
                    : dnsOnly ? null : await probe.CheckSiteAsync(resolver, template, domain, addresses, token);
                sites.Add(new(domain, attempts, error));
            }

            results[index] = new(resolver, template, index, sites);
        });

        return results.OrderByDescending(result => result.Eligible)
            .ThenByDescending(result => (double)result.Successful / result.Attempts)
            .ThenBy(result => result.Median)
            .ThenBy(result => result.Position)
            .ToArray();
    }
}
