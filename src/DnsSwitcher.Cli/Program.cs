using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using DnsSwitcher.Cli;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    const string help = """
        DnsSwitcher
          dnsswitcher interfaces
          dnsswitcher status --interface <имя>
          dnsswitcher test --interface <имя> [--plain] [--warp] [--config-dir <путь>]
          dnsswitcher connect --interface <имя> [--dns <IPv4>] [--warp] [--plain] [--config-dir <путь>]
          dnsswitcher disconnect --interface <имя>
          dnsswitcher warp <status|verify|traffic-only|start|stop>
          dnsswitcher zapret <status|start|stop|test>
          dnsswitcher update

        Windows: можно указать GUID адаптера. Linux: требуется systemd-resolved.
        На Linux используется обычный DNS. Права root нужны для connect, disconnect и test --warp.
        """;
    if (args is [] or ["--help"] or ["-h"] or ["help"])
    {
        Console.WriteLine(help);
        return 0;
    }
    if (args is ["--version"])
    {
        Console.WriteLine(ReleaseUpdates.InstalledVersion.ToString(3));
        return 0;
    }

    Options? options;
    try { options = args[0] == "update" ? null : Options.Parse(args); }
    catch (ArgumentException error)
    {
        Console.Error.WriteLine(error.Message);
        Console.Error.WriteLine(help);
        return 2;
    }

    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancel;
    try
    {
        if (options is null)
            return await UpdateCommands.RunAsync(args, cancellation.Token);
        if (options.Command is "warp" or "zapret")
            return await ComponentCommands.RunAsync(options.Command, args[1], cancellation.Token);
        if (OperatingSystem.IsWindows())
            return await RunWindowsAsync(options, cancellation.Token);
        if (OperatingSystem.IsLinux())
            return await RunLinuxAsync(options, cancellation.Token);
        throw new PlatformNotSupportedException("CLI поддерживает Windows и Linux.");
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Console.Error.WriteLine("Операция отменена.");
        return 130;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
    finally { Console.CancelKeyPress -= cancel; }
}

[SupportedOSPlatform("windows")]
static async Task<int> RunWindowsAsync(Options options, CancellationToken cancellation)
{
    var interfaces = NetworkBinding.List();
    if (options.Command == "interfaces")
    {
        foreach (var item in interfaces)
            Console.WriteLine($"{item.Name}\t{item.Id}");
        return 0;
    }

    var adapter = interfaces.FirstOrDefault(item =>
        string.Equals(item.Name, options.Interface, StringComparison.OrdinalIgnoreCase) ||
        Guid.TryParse(options.Interface, out var guid) && item.Id == guid)
        ?? throw new InvalidOperationException("Сетевой адаптер не найден. Запустите dnsswitcher interfaces.");
    if (options.Command == "status")
    {
        Console.WriteLine($"{adapter.Name}: {WindowsDns.Read(adapter.Id).Describe()}");
        return 0;
    }
    if (options.Command == "disconnect")
    {
        await DnsTrialSession.ApplyAsync(["reset", adapter.Id.ToString()]);
        Console.WriteLine($"{adapter.Name}: IPv4 DNS в автоматическом режиме.");
        return 0;
    }

    var network = NetworkBinding.Capture(adapter.Id);
    return await MeasureOrConnectAsync(options, network, LocalFiles.UserDirectory, ApplyAsync, WithWarpAsync, cancellation);

    Task ApplyAsync(Resolver resolver, Uri? template)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        return DnsTrialSession.ApplyAsync(["apply", adapter.Id.ToString(), resolver.Address.ToString(),
            template?.AbsoluteUri ?? "null", network.Fingerprint]);
    }

    async Task<int> WithWarpAsync(ResolverResult[] report, bool selectedOnly)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        await using var trial = await DnsTrialSession.StartAsync(network, cancellation);
        var (winner, passed) = await CheckWithWarpAsync(report, options.Command == "connect", trial.ApplyAsync, cancellation);
        if (winner is null)
            await trial.RevertAsync();
        else
            await trial.KeepAsync();
        return WarpResult(winner, passed, selectedOnly);
    }
}

[SupportedOSPlatform("linux")]
static async Task<int> RunLinuxAsync(Options options, CancellationToken cancellation)
{
    var interfaces = NetworkInterface.GetAllNetworkInterfaces()
        .Where(item => item.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
            item.Supports(NetworkInterfaceComponent.IPv4))
        .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    if (options.Command == "interfaces")
    {
        foreach (var item in interfaces)
            Console.WriteLine($"{item.Name}\t{item.OperationalStatus}");
        return 0;
    }

    var adapter = interfaces.FirstOrDefault(item => item.Name == options.Interface)
        ?? throw new InvalidOperationException("Сетевой интерфейс не найден. Запустите dnsswitcher interfaces.");
    var index = adapter.GetIPProperties().GetIPv4Properties()?.Index
        ?? throw new InvalidOperationException("У интерфейса нет индекса IPv4.");
    var backend = new ResolvedDns(adapter.Name, index);
    if (options.Command == "status")
    {
        var servers = await backend.ReadAsync(cancellation);
        Console.WriteLine($"{adapter.Name}: {(servers.Length == 0 ? "DNS-серверы интерфейса не заданы" : string.Join(", ", servers))}");
        return 0;
    }

    if (options.Command == "disconnect")
    {
        ResolvedDns.RequireRoot();
        var restored = await backend.RestoreAsync(cancellation);
        Console.WriteLine(restored ? $"{adapter.Name}: прежние DNS-серверы восстановлены."
            : $"{adapter.Name}: сохранённого переключения DnsSwitcher нет.");
        return 0;
    }

    if (options.Command == "connect" || options.Warp)
        ResolvedDns.RequireRoot();
    var network = NetworkBinding.CaptureLinux(adapter.Name);
    if (network.Index != index)
        throw new InvalidOperationException("Сетевой интерфейс изменился. Повторите команду.");
    var configDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    return await MeasureOrConnectAsync(options with { Plain = true }, network, Path.Combine(configDirectory, "dnsswitcher"),
        ApplyAsync, WithWarpAsync, cancellation);

    Task ApplyAsync(Resolver resolver, Uri? _)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();
        return backend.ApplyAsync(network, resolver.Address, cancellation);
    }

    async Task<int> WithWarpAsync(ResolverResult[] report, bool selectedOnly)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();
        ResolverResult? winner = null;
        var passed = 0;
        await backend.RunTrialAsync(network, async apply =>
        {
            (winner, passed) = await CheckWithWarpAsync(report, options.Command == "connect",
                candidate => apply(candidate.Resolver.Address), cancellation);
            return winner is not null;
        }, cancellation);
        return WarpResult(winner, passed, selectedOnly);
    }
}

static async Task<int> MeasureOrConnectAsync(Options options, NetworkBinding network, string defaultDirectory,
    Func<Resolver, Uri?, Task> apply, Func<ResolverResult[], bool, Task<int>> withWarp, CancellationToken cancellation)
{
    string ReadConfig(string name)
    {
        var path = Path.Combine(options.ConfigDirectory ?? defaultDirectory, name);
        return LocalFiles.ReadText(options.ConfigDirectory is not null || File.Exists(path)
            ? path : Path.Combine(AppContext.BaseDirectory, "defaults", name));
    }

    var resolvers = Configuration.ReadResolvers(ReadConfig("dns.config"));
    if (options.Plain)
        resolvers = resolvers.Select(item => item with { Template = null }).ToArray();

    Resolver selected;
    Uri? template;
    if (options.Address is { } address)
    {
        selected = resolvers.FirstOrDefault(item => item.Enabled && item.Address.Equals(address))
            ?? throw new InvalidOperationException("Указанный DNS отсутствует среди включённых записей dns.config.");
        template = selected.Template;
        if (options.Warp)
            return await withWarp([new ResolverResult(selected, template, 0, [])], true);
    }
    else
    {
        var domains = Configuration.ReadDomains(ReadConfig("servicesToUnblock.config"));
        var report = await new Benchmark(new NetworkProbe(network)).RunAsync(resolvers, domains, cancellation,
            dnsOnly: options.Warp);
        if (!network.IsCurrent())
            throw new InvalidOperationException("Сетевое подключение изменилось. Повторите проверку.");
        foreach (var result in report)
        {
            var latency = double.IsFinite(result.Median) ? result.Median.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            var state = !result.Resolver.Enabled ? "отключён" : !result.Eligible ? "не подходит"
                : options.Warp ? "DNS отвечает" : "подходит";
            Console.WriteLine($"{result.Resolver.Address}\t{(result.Template is null ? "DNS" : "DoH")}\t{result.Successful}/{result.Attempts}\t{latency}\t{state}");
            foreach (var site in result.Sites.Where(site => !site.Succeeded))
                Console.WriteLine($"  {site.Domain}: {site.Error ?? "нет ответа"}");
        }
        var winner = report.FirstOrDefault(item => item.Eligible);
        if (winner is null)
        {
            Console.Error.WriteLine("Подходящих DNS-серверов нет.");
            return 3;
        }
        if (options.Warp)
            return await withWarp(report, false);
        if (options.Command == "test")
            return 0;

        selected = winner.Resolver;
        template = winner.Template;
    }

    cancellation.ThrowIfCancellationRequested();
    if (!network.IsCurrent())
        throw new InvalidOperationException("Сетевое подключение изменилось. Повторите команду.");
    await apply(selected, template);
    Console.WriteLine($"Назначен {selected.Address} ({(template is null ? "DNS" : "DoH")}).");
    return 0;
}

static async Task<(ResolverResult? Winner, int Passed)> CheckWithWarpAsync(ResolverResult[] report, bool keepWinner,
    Func<ResolverResult, Task> apply, CancellationToken cancellation)
{
    var warp = new WarpClient();
    var probe = new NetworkProbe();
    await warp.VerifyModeAsync(cancellation);
    async Task DisconnectAsync(CancellationToken token) =>
        _ = await warp.DisconnectIfInstalledAsync(token);

    var keep = false;
    try
    {
        await DisconnectAsync(cancellation);
        var outcome = await CandidateSelection.CheckWithWarpAsync(report, keepWinner, async (candidate, token) =>
        {
            await apply(candidate);
            await warp.EnsureConnectedAsync(token);
            token.ThrowIfCancellationRequested();
            var passed = true;
            foreach (var site in candidate.Sites)
            {
                var error = await probe.CheckSiteAsync(candidate.Resolver, candidate.Template, site.Domain, [], token);
                passed &= error is null;
                Console.WriteLine($"  {candidate.Resolver.Address} · {site.Domain}: {error ?? "HTTPS доступен с WARP"}");
            }
            if (!await warp.IsConnectedAsync(token))
                throw new InvalidOperationException("WARP отключился во время проверки.");
            Console.WriteLine($"WARP\t{candidate.Resolver.Address}\t{(passed ? "Прошёл с WARP" : "Сбой с WARP")}");
            return passed;
        }, DisconnectAsync, cancellation);
        keep = outcome.Winner is not null;
        return outcome;
    }
    finally
    {
        if (!keep)
            await DisconnectAsync(CancellationToken.None);
    }
}

static int WarpResult(ResolverResult? winner, int passed, bool selectedOnly)
{
    if (winner is not null)
        Console.WriteLine(selectedOnly ? $"Назначен {winner.Resolver.Address}. WARP подключён."
            : $"Назначен {winner.Resolver.Address}. Все домены прошли проверку с WARP.");
    else
        Console.WriteLine($"Проверка с WARP завершена. Подходящих DNS: {passed}. Предыдущий DNS восстановлен.");
    return passed > 0 ? 0 : 3;
}

internal sealed record Options(string Command, string? Interface, string? ConfigDirectory, IPAddress? Address,
    bool Plain, bool Warp)
{
    public static Options Parse(string[] args)
    {
        var command = args[0];
        if (command is "warp" or "zapret")
        {
            var supported = args is [_, "start" or "stop" or "status"] ||
                command == "warp" && args is [_, "verify" or "traffic-only"] ||
                command == "zapret" && args is [_, "test"];
            if (!supported)
                throw new ArgumentException($"Укажите подкоманду для {command}.");
            return new(command, null, null, null, false, false);
        }
        if (command is not ("interfaces" or "status" or "test" or "connect" or "disconnect"))
            throw new ArgumentException($"Неизвестная команда «{command}».");

        string? adapter = null;
        string? configDirectory = null;
        IPAddress? address = null;
        var plain = false;
        var withWarp = false;
        var dnsCommand = command is "test" or "connect";
        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--interface" when command != "interfaces" && adapter is null:
                    adapter = ReadValue(args, ref index);
                    break;
                case "--plain" when dnsCommand && !plain:
                    plain = true;
                    break;
                case "--warp" when dnsCommand && !withWarp:
                    withWarp = true;
                    break;
                case "--config-dir" when dnsCommand && configDirectory is null:
                    configDirectory = ReadValue(args, ref index);
                    break;
                case "--dns" when command == "connect" && address is null:
                    address = Configuration.ParseIPv4(ReadValue(args, ref index))
                        ?? throw new ArgumentException("Для --dns укажите корректный IPv4-адрес.");
                    break;
                default:
                    throw new ArgumentException($"Неизвестный или повторный параметр «{args[index]}».");
            }
        }
        if (command != "interfaces" && adapter is null)
            throw new ArgumentException("Укажите --interface. Список доступен через dnsswitcher interfaces.");
        return new(command, adapter, configDirectory, address, plain, withWarp);
    }

    private static string ReadValue(string[] args, ref int index)
    {
        var option = args[index++];
        if (index >= args.Length || string.IsNullOrWhiteSpace(args[index]) || args[index].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"Для {option} требуется значение.");
        return args[index];
    }
}
