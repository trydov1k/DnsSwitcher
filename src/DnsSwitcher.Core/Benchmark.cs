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
    public static ResolverResult Skipped(Resolver resolver, int position) => new(resolver, null, position, []);

    public bool Eligible => Resolver.Enabled && Sites.All(site => site.Succeeded);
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
    public async Task<ResolverResult[]> RunAsync(Resolver[] resolvers, string[] domains,
        CancellationToken cancellation, bool dnsOnly = false)
    {
        var enabled = Enumerable.Range(0, resolvers.Length).Where(index => resolvers[index].Enabled);
        var results = new ResolverResult?[resolvers.Length];
        await Parallel.ForEachAsync(enabled, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellation
        }, async (index, token) =>
        {
            var resolver = resolvers[index];
            var template = resolver.Template;
            var sites = await ResolveSitesAsync(resolver, template, domains, token);
            if (template is not null && sites.Any(site => !site.Succeeded))
            {
                template = null;
                sites = await ResolveSitesAsync(resolver, template, domains, token);
            }

            if (!dnsOnly)
            {
                for (var siteIndex = 0; siteIndex < sites.Length; siteIndex++)
                {
                    var site = sites[siteIndex];
                    if (!site.Succeeded)
                        continue;

                    var addresses = site.Attempts.SelectMany(attempt => attempt.Addresses).Distinct().ToArray();
                    var error = await probe.CheckSiteAsync(resolver, template, site.Domain, addresses, token);
                    sites[siteIndex] = site with { Error = error };
                }
            }

            results[index] = new(resolver, template, index, sites);
        });

        return results.Select((result, index) => result ?? ResolverResult.Skipped(resolvers[index], index))
            .OrderByDescending(result => result.Resolver.Enabled)
            .ThenByDescending(result => result.Eligible)
            .ThenByDescending(result => result.Attempts == 0 ? 0 : (double)result.Successful / result.Attempts)
            .ThenBy(result => result.Median)
            .ThenBy(result => result.Position)
            .ToArray();
    }

    private async Task<SiteResult[]> ResolveSitesAsync(Resolver resolver, Uri? template, string[] domains,
        CancellationToken cancellation)
    {
        var sites = new List<SiteResult>(domains.Length);
        foreach (var domain in domains)
        {
            var attempts = new List<DnsAttempt>(3);
            for (var attempt = 0; attempt < 3; attempt++)
                attempts.Add(await probe.ResolveAsync(resolver, template, domain, cancellation));

            var error = attempts.Any(attempt => attempt.Succeeded) ? null : "Нет IPv4-ответа DNS.";
            sites.Add(new(domain, attempts, error));
        }

        return sites.ToArray();
    }
}
