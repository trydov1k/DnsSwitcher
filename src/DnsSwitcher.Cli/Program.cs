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
          dnsswitcher test --interface <имя> [--plain] [--config-dir <путь>]
          dnsswitcher connect --interface <имя> [--dns <IPv4>] [--plain] [--config-dir <путь>]
          dnsswitcher disconnect --interface <имя>

        Windows: можно указать GUID адаптера. Linux: требуется systemd-resolved.
        На Linux используется обычный DNS. Для connect и disconnect на Linux нужны права root.
        """;
    if (args is [] or ["--help"] or ["-h"] or ["help"])
    {
        Console.WriteLine(help);
        return 0;
    }

    Options options;
    try { options = Options.Parse(args); }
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
    return await MeasureOrConnectAsync(options, network, LocalFiles.UserDirectory, ApplyAsync, cancellation);

    Task ApplyAsync(Resolver resolver, Uri? template)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        return DnsTrialSession.ApplyAsync(["apply", adapter.Id.ToString(), resolver.Address.ToString(),
            template?.AbsoluteUri ?? "null", network.Fingerprint]);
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

    if (options.Command == "connect")
        ResolvedDns.RequireRoot();
    var network = NetworkBinding.CaptureLinux(adapter.Name);
    if (network.Index != index)
        throw new InvalidOperationException("Сетевой интерфейс изменился. Повторите команду.");
    var configDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    return await MeasureOrConnectAsync(options with { Plain = true }, network, Path.Combine(configDirectory, "dnsswitcher"),
        ApplyAsync, cancellation);

    Task ApplyAsync(Resolver resolver, Uri? _)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();
        return backend.ApplyAsync(network, resolver.Address, cancellation);
    }
}

static async Task<int> MeasureOrConnectAsync(Options options, NetworkBinding network, string defaultDirectory,
    Func<Resolver, Uri?, Task> apply, CancellationToken cancellation)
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
    }
    else
    {
        var domains = Configuration.ReadDomains(ReadConfig("servicesToUnblock.config"));
        var report = await new Benchmark(new NetworkProbe(network)).RunAsync(resolvers, domains, cancellation);
        if (!network.IsCurrent())
            throw new InvalidOperationException("Сетевое подключение изменилось. Повторите проверку.");
        foreach (var result in report)
        {
            var latency = double.IsFinite(result.Median) ? result.Median.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            var state = result.Resolver.Enabled ? result.Eligible ? "подходит" : "не подходит" : "отключён";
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

internal sealed record Options(string Command, string? Interface, string? ConfigDirectory, IPAddress? Address, bool Plain)
{
    public static Options Parse(string[] args)
    {
        var command = args[0];
        if (command is not ("interfaces" or "status" or "test" or "connect" or "disconnect"))
            throw new ArgumentException($"Неизвестная команда «{command}».");

        string? adapter = null;
        string? configDirectory = null;
        IPAddress? address = null;
        var plain = false;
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
        return new(command, adapter, configDirectory, address, plain);
    }

    private static string ReadValue(string[] args, ref int index)
    {
        var option = args[index++];
        if (index >= args.Length || string.IsNullOrWhiteSpace(args[index]) || args[index].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"Для {option} требуется значение.");
        return args[index];
    }
}
