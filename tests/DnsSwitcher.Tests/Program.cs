using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Updater selects only the verified asset for a newer stable edition", () => Check(() =>
    {
        var assets = new[] { "DnsSwitcher-Setup-x64.exe", "DnsSwitcher-Server-Setup-x64.exe",
            "DnsSwitcher-Linux-Desktop-x64.deb", "DnsSwitcher-Linux-Server-x64.tar.gz" };
        var installed = new Version(0, 6, 0, 0);
        JsonElement Release(string tag, bool prerelease = false, string host = "github.com", string? digest = null) =>
            JsonSerializer.SerializeToElement(new
            {
                draft = false, prerelease, tag_name = tag,
                assets = assets.Select(name => new
                {
                    name, state = "uploaded", size = 8, digest = digest ?? ("sha256:" + new string('a', 64)),
                    browser_download_url = $"https://{host}/trydov1k/DnsSwitcher/releases/download/{tag}/{name}"
                })
            });

        foreach (var edition in Enum.GetValues<UpdateEdition>())
        {
            var update = ReleaseUpdates.SelectUpdate(Release("v0.7.0"), installed, edition);
            Assert(update?.FileName == assets[(int)edition], $"Select the exact published asset for {edition}");
        }
        Assert(ReleaseUpdates.SelectUpdate(Release("v0.6.0"), installed, UpdateEdition.WindowsDesktop) is null,
            "Do not reinstall the same version");
        Assert(ReleaseUpdates.SelectUpdate(Release("v0.5.0"), installed, UpdateEdition.WindowsDesktop) is null,
            "Do not downgrade");
        Assert(ReleaseUpdates.SelectUpdate(Release("v0.7.0", prerelease: true), installed, UpdateEdition.WindowsDesktop) is null,
            "Do not offer a prerelease");
        Assert(ReleaseUpdates.SelectUpdate(Release("v0.7.0", host: "example.com"), installed, UpdateEdition.WindowsDesktop) is null,
            "Do not accept an unrelated download host");
        Assert(ReleaseUpdates.SelectUpdate(Release("v0.7.0", digest: ""), installed, UpdateEdition.WindowsDesktop) is null,
            "Require the uploaded asset digest");
    })),
    ("Updater rejects changed release bytes", async () =>
    {
        var source = new byte[] { 1, 2, 3 };
        var update = new ReleaseUpdate(new Version(0, 7, 0), "package", new Uri("https://github.com"),
            source.Length, Convert.ToHexString(SHA256.HashData(source)));
        using var original = new MemoryStream(source);
        using var changed = new MemoryStream([1, 2, 4]);
        using var partial = new MemoryStream([1, 2]);
        Assert(await ReleaseUpdates.VerifyAsync(original, update, CancellationToken.None), "Accept matching bytes");
        Assert(!await ReleaseUpdates.VerifyAsync(changed, update, CancellationToken.None), "Reject a changed hash");
        Assert(!await ReleaseUpdates.VerifyAsync(partial, update, CancellationToken.None), "Reject a partial package");
    }),
    ("Zapret chooses a strategy only from the current installation and detects stale reports", () => Check(() =>
    {
        var available = new[] { "general.bat", "general (ALT9).bat" };
        var text = "Config: general (ALT9).bat (Type: standard)\r\nBest strategy: general (alt9).bat\r\n";
        Assert(ZapretReport.ReadStrategy(text, available) == available[1], "Use the installed file name");
        Assert(ZapretReport.ReadStrategy("Best strategy: ..\\general.bat", available) is null, "Reject paths");
        Assert(ZapretReport.ReadStrategy("Best strategy: removed.bat", available) is null, "Reject removed strategies");
        Assert(ZapretReport.ReadStrategy("Best strategy: ", available) is null, "Handle no winner");
        var now = new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);
        var report = new ZapretReport(now, text, available[1]);
        Assert(!report.IsStale(now.AddHours(24)) && report.IsStale(now.AddHours(24).AddSeconds(1)),
            "An offer to retest is triggered only after one day");
    })),
    ("Automatic WARP connection defaults on and preserves explicit settings", () => Check(() =>
    {
        Assert(new UserSettings().AutoConnectWarp, "New settings enable auto-connect");
        Assert(JsonSerializer.Deserialize<UserSettings>("{}")?.AutoConnectWarp == true,
            "A saved file without the option uses the default");
        Assert(JsonSerializer.Deserialize<UserSettings>("""{"AutoConnectWarp":false,"UseDoh":false}""")?.AutoConnectWarp == false,
            "A saved opt-out stays off");
    })),
    ("First launch uses the bundled defaults and preserves user configurations", () => Check(() =>
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var defaults = Path.Combine(AppContext.BaseDirectory, "defaults");
        var dnsDefault = LocalFiles.ReadText(Path.Combine(defaults, "dns.config"));
        var sitesDefault = LocalFiles.ReadText(Path.Combine(defaults, "servicesToUnblock.config"));
        Configuration.ReadResolvers(dnsDefault);
        Configuration.ReadDomains(sitesDefault);

        try
        {
            var fresh = Path.Combine(directory, "fresh");
            Assert(LocalFiles.Initialize(fresh).Initialized, "A first launch finishes initialization");
            Assert(LocalFiles.ReadText(Path.Combine(fresh, "dns.config")) == dnsDefault &&
                LocalFiles.ReadText(Path.Combine(fresh, "servicesToUnblock.config")) == sitesDefault,
                "Both user configs come from the bundled defaults");

            var custom = Path.Combine(directory, "custom");
            Directory.CreateDirectory(custom);
            var dnsPath = Path.Combine(custom, "dns.config");
            var sitesPath = Path.Combine(custom, "servicesToUnblock.config");
            const string customDns = "192.0.2.1 null";
            LocalFiles.Save(dnsPath, customDns);
            LocalFiles.Initialize(custom);
            Assert(LocalFiles.ReadText(dnsPath) == customDns && LocalFiles.ReadText(sitesPath) == sitesDefault,
                "Only the missing config is seeded");

            const string customSites = "example.org";
            LocalFiles.Save(sitesPath, customSites);
            LocalFiles.Initialize(custom);
            Assert(LocalFiles.ReadText(dnsPath) == customDns && LocalFiles.ReadText(sitesPath) == customSites,
                "Later launches keep both user configs");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    })),
    ("Configuration keeps resolver order and parses DoH", () => Check(() =>
    {
        var servers = Configuration.ReadResolvers("// Group\n192.0.2.1 https://dns.example/dns-query\n192.0.2.2\n192.0.2.2 null");
        Assert(servers.Length == 2 && servers[0].Group == "Group", "Resolver order, groups and deduplication");
        Assert(servers[0].Template?.Host == "dns.example", "DoH enabled");
        Assert(servers[1].Template is null, "Plain DNS");
    })),
    ("Configuration rejects conflicting or invalid DNS entries", () => Check(() =>
    {
        Throws<FormatException>(() => Configuration.ReadResolvers("192.0.2.1 null\n192.0.2.1 https://dns.example/query"));
        Throws<FormatException>(() => Configuration.ReadResolvers("192.0.2.1 http://dns.example/query"));
        Throws<FormatException>(() => Configuration.ReadResolvers("2001:db8::1 null"));
        Throws<FormatException>(() => Configuration.ReadResolvers("// Empty"));
    })),
    ("Disabled DNS entries appear after measured candidates without network probes", async () =>
    {
        var resolvers = Configuration.ReadResolvers(
            "// Group\ndisabled 192.0.2.4 https://dns.example/query\ndisabled 192.0.2.3\n192.0.2.1 null");
        Assert(resolvers.Length == 3 && !resolvers[0].Enabled && !resolvers[1].Enabled && resolvers[2].Enabled &&
            resolvers[0].Group == "Group" && resolvers[0].Template?.Host == "dns.example",
            "Disabled entries keep their position, group and DoH address; legacy entries remain enabled");
        Throws<FormatException>(() => Configuration.ReadResolvers("192.0.2.1 null\ndisabled 192.0.2.1 null"));
        Throws<FormatException>(() => Configuration.ReadResolvers("disabled"));

        var probe = new ControlledProbe();
        var benchmark = new Benchmark(probe);
        var results = await benchmark.RunAsync(resolvers, ["example.org"], default);
        Assert(results.Select(result => result.Resolver).SequenceEqual([resolvers[2], resolvers[0], resolvers[1]]) &&
            results[0].Eligible && results.Skip(1).All(result => !result.Eligible && result.Attempts == 0) &&
            probe.DohCalls == 0 && probe.HttpsCalls == 1, "Disabled entries are listed after checked and ranked entries");

        var skipped = new ProtocolProbe();
        results = await new Benchmark(skipped).RunAsync(resolvers[..2], ["example.org"], default, dnsOnly: true);
        Assert(results.Length == 2 && results.All(result => !result.Eligible && result.Sites.Count == 0) &&
            skipped.Dns.Count == 0 && skipped.Https.Count == 0,
            "An all-disabled list is displayed without network probes, including in WARP mode");

        results = await benchmark.RunAsync([resolvers[0] with { Enabled = true }], ["chatgpt.com"], default);
        Assert(results.Single().Eligible && probe.DohCalls == 3, "Re-enabling a resolver restores its original DoH probe");
    }),
    ("Domains are normalized and validated", () => Check(() =>
    {
        var sites = Configuration.ReadDomains("ChatGPT.com\nchatgpt.com.\nпример.рф");
        Assert(sites.SequenceEqual(["chatgpt.com", "xn--e1afmkfd.xn--p1ai"]), "Normalized domains");
        Throws<FormatException>(() => Configuration.ReadDomains("https://chatgpt.com/"));
        Throws<FormatException>(() => Configuration.ReadDomains("example..org"));
        Throws<FormatException>(() => Configuration.ReadDomains(""));
    })),
    ("DNS decoder accepts matching compressed answer and rejects another question", () => Check(() =>
    {
        byte[] response = [.. DnsMessage.Query("example.org", 42), 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 1];
        response[2] = 0x81;
        response[3] = 0x80;
        response[7] = 1;
        Assert(DnsMessage.ReadAnswers(response, 42, "EXAMPLE.org").Single().ToString() == "192.0.2.1", "Matching response");
        Throws<IOException>(() => DnsMessage.ReadAnswers(response, 24, "example.org"));
        Throws<IOException>(() => DnsMessage.ReadAnswers(response, 42, "other.example"));
    })),
    ("Site access outranks DNS speed, then reliability, latency and input order", async () =>
    {
        var configs = Configuration.ReadResolvers("192.0.2.5\n192.0.2.3\n192.0.2.2\n192.0.2.1 https://dns.example/query\n192.0.2.4");
        var probe = new ControlledProbe();
        var report = await new Benchmark(probe).RunAsync(configs, ["chatgpt.com", "example.org"], default);
        Assert(report.Select(result => result.Resolver.Address.ToString())
            .SequenceEqual(["192.0.2.5", "192.0.2.1", "192.0.2.2", "192.0.2.3", "192.0.2.4"]), "Sorted results");
        Assert(report[0].Successful == 6 && report[0].Median == 15, "Counts and median");
        Assert(report[3].Successful == 4, "DNS failures count against reliability");
        Assert(!report[^1].Eligible && report[^1].Sites.Last().Error == "HTTPS: HTTP 403.", "Required site gate");
        Assert(probe.DohCalls == 6, "Only the configured resolver uses DoH");
    }),
    ("DoH is preferred and falls back as a whole when a required domain cannot resolve", async () =>
    {
        var resolver = Configuration.ReadResolvers("192.0.2.1 https://dns.example/query")[0];
        var domains = new[] { "chatgpt.com", "example.org" };

        var probe = new ProtocolProbe();
        var result = (await new Benchmark(probe).RunAsync([resolver], domains, default)).Single();
        Assert(result.Template == resolver.Template && result.Eligible && probe.Dns.Count == 6 && probe.Dns.All(doh => doh),
            "Working DoH must pass without querying classic DNS");

        probe = new ProtocolProbe(dohFails: true);
        result = (await new Benchmark(probe).RunAsync([resolver], domains, default)).Single();
        Assert(result.Template is null && result.Eligible && result.Successful == 6 && result.Attempts == 6,
            "Only the working classic protocol contributes to the ranking");
        Assert(probe.Dns.Count == 12 && probe.Dns.Take(6).All(doh => doh) &&
            probe.Dns.Skip(6).All(doh => !doh), "Try DoH before rerunning all domains in classic DNS");
        Assert(probe.Https.SequenceEqual([false, false]), "Web checks use the selected protocol");

        probe = new ProtocolProbe(dohFails: true, plainFails: true);
        result = (await new Benchmark(probe).RunAsync([resolver], domains, default, dnsOnly: true)).Single();
        Assert(!result.Eligible && result.Template is null && probe.Https.Count == 0,
            "Both unavailable protocols must fail before WARP");

        probe = new ProtocolProbe(siteFails: true);
        result = (await new Benchmark(probe).RunAsync([resolver], domains, default)).Single();
        Assert(result.Template == resolver.Template && !result.Eligible && probe.Dns.Count == 6 && probe.Dns.All(doh => doh),
            "An HTTP failure alone does not downgrade the working DNS protocol");
    }),
    ("WARP ranking defers HTTPS and tries eligible DNS candidates in order", async () =>
    {
        var configs = Configuration.ReadResolvers("192.0.2.4\n192.0.2.1\n192.0.2.2");
        var probe = new ControlledProbe();
        var report = await new Benchmark(probe).RunAsync(configs, ["chatgpt.com", "example.org"],
            default, dnsOnly: true);
        Assert(probe.HttpsCalls == 0 && report.All(candidate => candidate.Eligible),
            "A failed site without WARP cannot eliminate a candidate");

        var steps = new List<string>();
        Task<bool> Verify(ResolverResult candidate, CancellationToken cancellation)
        {
            var address = candidate.Resolver.Address.ToString();
            steps.Add(address);
            return Task.FromResult(address == "192.0.2.1");
        }

        Task Disconnect(CancellationToken cancellation)
        {
            steps.Add("disconnect");
            return Task.CompletedTask;
        }

        var selection = await CandidateSelection.CheckWithWarpAsync(report, true, Verify, Disconnect, default);
        Assert(steps.SequenceEqual(["192.0.2.4", "disconnect", "192.0.2.1"]) &&
            selection.Winner?.Resolver.Address.ToString() == "192.0.2.1",
            "Connecting disconnects between candidates and keeps WARP with the first winner");

        steps.Clear();
        selection = await CandidateSelection.CheckWithWarpAsync(report, false, Verify, Disconnect, default);
        Assert(steps.SequenceEqual(["192.0.2.4", "disconnect", "192.0.2.1", "disconnect", "192.0.2.2", "disconnect"]) &&
            selection.Winner is null && selection.Passed == 1, "Manual checks disconnect after every candidate");

        steps.Clear();
        selection = await CandidateSelection.CheckWithWarpAsync(report, true,
            (_, _) => Task.FromResult(false), Disconnect, default);
        Assert(selection.Winner is null && steps.SequenceEqual(["disconnect", "disconnect", "disconnect"]),
            "A full failure leaves WARP disconnected");
    }),
    ("WARP status waits for a connected state", () => Check(() =>
    {
        Assert(WarpClient.IsConnected("Status update: Connected\r\n"), "Connected CLI status");
        Assert(!WarpClient.IsConnected("Status update: Connecting\r\n"), "Connecting is not ready");
        Assert(!WarpClient.IsConnected("Status update: Disconnected\r\n"), "Disconnected is not ready");
        Assert(WarpClient.IsConnected("\u001b[32mStatus update: Connected (healthy)\u001b[0m\r\n"),
            "A decorated connected state is recognized");
        Assert(!WarpClient.IsConnected("Status update: Unable\nReason: Previously Connected"),
            "The reason text cannot confirm the connection");
        Assert(WarpClient.DescribeStatus("Status update: Unable\r\nReason: Registration Missing")
            == "Status update: Unable · Reason: Registration Missing", "The timeout retains the reported reason");
    })),
    ("WARP resets the connection once after a DNS lookup failure", async () =>
    {
        var failedStatus = "Status update: Unable\nReason: CF_DNS_LOOKUP_FAILURE";
        foreach (var secondStatus in new[] { "Status update: Connected", "Status update: Unable\nReason: DnsLookupFailed" })
        {
            var calls = new List<string>();
            var responses = new Queue<string>([
                "Status update: Disconnected", "Success", failedStatus, failedStatus, "Success",
                "Status update: Disconnected", "Status update: Disconnected", "Success", secondStatus
            ]);
            var warp = new WarpClient((command, _) =>
            {
                calls.Add(command);
                return Task.FromResult(responses.Dequeue());
            });

            var failedAgain = false;
            try
            {
                await warp.EnsureConnectedAsync(default);
            }
            catch (InvalidOperationException error)
            {
                failedAgain = true;
                Assert(error.Message.Contains("DnsLookupFailed") && error.Message.Contains("CF_DNS_LOOKUP_FAILURE"),
                    "Both DNS lookup failures are reported");
            }

            Assert(failedAgain == !WarpClient.IsConnected(secondStatus), "The second attempt determines the result");
            Assert(calls.SequenceEqual(["status", "connect", "status", "status", "disconnect", "status", "status", "connect", "status"]),
                "Recovery confirms the disconnect before issuing one new connect");
        }
    }),
    ("WARP shutdown waits for Disconnected and skips an already disconnected client", async () =>
    {
        var calls = new List<string>();
        var responses = new Queue<string>(["Status update: Connected", "Success", "Status update: Disconnected"]);
        var warp = new WarpClient((command, _) =>
        {
            calls.Add(command);
            return Task.FromResult(responses.Dequeue());
        });

        Assert(await warp.DisconnectIfInstalledAsync(default), "WARP shutdown was confirmed");
        Assert(calls.SequenceEqual(["status", "disconnect", "status"]), "Shutdown checks the resulting WARP status");

        calls.Clear();
        responses.Enqueue("Status update: Disconnected");
        Assert(await warp.DisconnectIfInstalledAsync(default), "An already stopped client succeeds");
        Assert(calls.SequenceEqual(["status"]), "An already stopped client receives no disconnect command");
    }),
    ("The active tray icon represents applied and still effective DNS", () => Check(() =>
    {
        var adapter = Guid.NewGuid();
        var active = DnsState.Manual("192.0.2.1", null);
        var journal = new SwitchJournal(new Assignment(adapter, active));

        Assert(journal.IsAppliedTo(adapter, active), "An effective assignment is active");
        Assert(!journal.IsAppliedTo(Guid.NewGuid(), active), "Another adapter does not count");
        Assert(!journal.IsAppliedTo(adapter, DnsState.Automatic), "Automatic DNS is inactive");
        Assert(!journal.IsAppliedTo(adapter, DnsState.Manual("192.0.2.1", "https://dns.example/query")),
            "An externally changed DoH mode no longer matches the assignment");
        Assert(!(journal with { Trial = new TrialChange(adapter, DnsState.Automatic, null) }).IsAppliedTo(adapter, active),
            "A trial must succeed before the tray icon changes");
    })),
    ("Unencrypted and encrypted Windows DNS states are distinct", () => Check(() =>
    {
        var classic = DnsState.Manual("192.0.2.1", null);
        var doh = DnsState.Manual("192.0.2.1", "https://dns.example/query");
        Assert(classic.Matches(new DnsState(["192.0.2.1"], [])), "Empty DoH properties");
        Assert(!classic.Matches(doh) && !doh.Matches(DnsState.Automatic), "Mode and address both matter");
    }))
};

foreach (var test in tests)
{
    await test.Run();
    Console.WriteLine($"PASS {test.Name}");
}

static Task Check(Action test)
{
    test();
    return Task.CompletedTask;
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

internal sealed class ControlledProbe : INetworkProbe
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(IPAddress, string), int> counts = new();
    private int dohCalls;
    private int httpsCalls;
    public int DohCalls => dohCalls;
    public int HttpsCalls => httpsCalls;

    public Task<DnsAttempt> ResolveAsync(Resolver resolver, Uri? template, string domain, CancellationToken cancellation)
    {
        if (template is not null)
            Interlocked.Increment(ref dohCalls);

        var calls = counts.AddOrUpdate((resolver.Address, domain), 1, (_, previous) => previous + 1);
        var tail = resolver.Address.GetAddressBytes()[3];
        DnsAttempt result = tail == 3 && calls == 1 ? new([], 0, "Timeout")
            : new([IPAddress.Parse("198.51.100.1")], tail switch { 1 or 5 => 15, 2 => 20, _ => 3 }, null);
        return Task.FromResult(result);
    }

    public Task<string?> CheckSiteAsync(Resolver resolver, Uri? template, string domain,
        IReadOnlyList<IPAddress> addresses, CancellationToken cancellation)
    {
        Interlocked.Increment(ref httpsCalls);
        return Task.FromResult(resolver.Address.GetAddressBytes()[3] == 4 && domain == "example.org" ? "HTTPS: HTTP 403." : null);
    }
}

internal sealed class ProtocolProbe(bool dohFails = false, bool plainFails = false, bool siteFails = false) : INetworkProbe
{
    public List<bool> Dns { get; } = [];
    public List<bool> Https { get; } = [];

    public Task<DnsAttempt> ResolveAsync(Resolver resolver, Uri? template, string domain, CancellationToken cancellation)
    {
        var doh = template is not null;
        Dns.Add(doh);
        var failed = domain == "example.org" && (doh ? dohFails : plainFails);
        return Task.FromResult<DnsAttempt>(failed
            ? new([], 0, "Timeout") : new([IPAddress.Parse("198.51.100.1")], 10, null));
    }

    public Task<string?> CheckSiteAsync(Resolver resolver, Uri? template, string domain,
        IReadOnlyList<IPAddress> addresses, CancellationToken cancellation)
    {
        Https.Add(template is not null);
        return Task.FromResult(siteFails ? "HTTPS: HTTP 403." : null);
    }
}
