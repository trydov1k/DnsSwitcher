using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DnsSwitcher.Infrastructure;

public sealed class WarpClient
{
    private readonly Func<string, CancellationToken, Task<string>> run;

    public WarpClient() : this(RunAsync) { }

    internal WarpClient(Func<string, CancellationToken, Task<string>> run) => this.run = run;

    public async Task VerifyModeAsync(CancellationToken cancellation)
    {
        var settings = await run("settings", cancellation);
        if (!Regex.IsMatch(settings, @"\bTunnelOnly\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidOperationException("В Cloudflare One Client требуется режим Traffic only (TunnelOnly).");
    }

    public async Task SetTrafficOnlyAsync(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Настройте режим Traffic only в интерфейсе Cloudflare.");
        await run("traffic-only", cancellation);
        await VerifyModeAsync(cancellation);
    }

    public async Task<bool> IsInstalledAsync(CancellationToken cancellation)
    {
        try { await run("status", cancellation); }
        catch (WarpCliNotFoundException) { return false; }
        catch (WarpCommandException) { return true; }
        return true;
    }

    public async Task EnsureConnectedAsync(CancellationToken cancellation, Action<string>? reportStatus = null)
    {
        try
        {
            await ConnectAsync(cancellation, reportStatus);
        }
        catch (WarpDnsLookupException firstFailure)
        {
            reportStatus?.Invoke("Ошибка разрешения DNS в WARP. Отключаем клиент перед повторным подключением.");
            try
            {
                if (!await DisconnectIfInstalledAsync(cancellation))
                    throw new InvalidOperationException("Команда warp-cli не найдена.");

                reportStatus?.Invoke("WARP отключён. Повторяем подключение.");
                await ConnectAsync(cancellation, reportStatus, recovering: true);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"Не удалось переподключить WARP после ошибки DNS. {error.Message} Первый сбой: {firstFailure.Message}",
                    error);
            }
        }
    }

    private async Task ConnectAsync(CancellationToken cancellation, Action<string>? reportStatus, bool recovering = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var last = "клиент ещё не прислал статус";
        try
        {
            var output = await run("status", deadline.Token);
            last = DescribeStatus(output);
            if (IsConnected(output))
                return;
            ThrowOnDnsLookupFailure(output);

            reportStatus?.Invoke(last);
            await run("connect", deadline.Token);
            var requestedAt = Stopwatch.GetTimestamp();
            var retried = false;
            while (true)
            {
                output = await run("status", deadline.Token);
                if (IsConnected(output))
                    return;
                ThrowOnDnsLookupFailure(output);
                var current = DescribeStatus(output);
                if (!string.Equals(current, last, StringComparison.Ordinal))
                {
                    last = current;
                    reportStatus?.Invoke(last);
                }

                if (!recovering && !retried && Stopwatch.GetElapsedTime(requestedAt) >= TimeSpan.FromSeconds(12) &&
                    ReportsState(output, "Disconnected"))
                {
                    retried = true;
                    reportStatus?.Invoke($"Повторяем команду подключения · {last}");
                    await run("connect", deadline.Token);
                }

                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
            }
        }
        catch (WarpCommandException error) when (IsDnsLookupFailure(error.Message))
        {
            throw new WarpDnsLookupException(error.Message);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"WARP не подключился за 40 секунд. Последний статус: {last}");
        }
    }

    public async Task<bool> DisconnectIfInstalledAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var last = "клиент ещё не прислал статус";
        try
        {
            var status = await run("status", deadline.Token);
            last = DescribeStatus(status);
            if (ReportsState(status, "Disconnected"))
                return true;

            await run("disconnect", deadline.Token);
            while (true)
            {
                status = await run("status", deadline.Token);
                last = DescribeStatus(status);
                if (ReportsState(status, "Disconnected"))
                    return true;

                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
            }
        }
        catch (WarpCliNotFoundException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"WARP не подтвердил отключение за 15 секунд. Последний статус: {last}");
        }
    }

    public async Task<string?> ReadConnectionStatusAsync(CancellationToken cancellation)
    {
        try
        {
            var output = await run("status", cancellation);
            if (IsConnected(output))
                return "подключён";
            if (ReportsState(output, "Disconnected"))
                return "отключён";
            if (ReportsState(output, "Connecting"))
                return "подключается";
            if (ReportsState(output, "Disconnecting"))
                return "отключается";
            return "статус недоступен";
        }
        catch (WarpCliNotFoundException)
        {
            return null;
        }
    }

    public async Task<bool> IsConnectedAsync(CancellationToken cancellation) =>
        IsConnected(await run("status", cancellation));

    internal static bool IsConnected(string output) => ReportsState(output, "Connected");

    private static bool ReportsState(string output, string expected)
    {
        foreach (var line in StatusLines(output))
        {
            var state = Regex.Replace(line, @"^Status(?:\s+update)?\s*:\s*", "",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (Regex.IsMatch(state, $"^{expected}\\s*(?:$|\\([^\\r\\n]*\\)$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    private static void ThrowOnDnsLookupFailure(string output)
    {
        if (IsDnsLookupFailure(output))
            throw new WarpDnsLookupException(DescribeStatus(output));
    }

    private static bool IsDnsLookupFailure(string output) =>
        StatusLines(output).Any(line => Regex.IsMatch(line,
            @"\b(?:CF_DNS_LOOKUP_FAILURE|DNS[\s_-]*Lookup[\s_-]*(?:Failure|Failed)|Failed to resolve (?:a )?hostname|Ошибка разрешения DNS)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    internal static string DescribeStatus(string output)
    {
        var detail = string.Join(" · ", StatusLines(output));
        if (detail.Length == 0)
            return "пустой ответ warp-cli";
        return detail.Length <= 360 ? detail : detail[..360] + "…";
    }

    private static IEnumerable<string> StatusLines(string output) =>
        Regex.Replace(output, @"\x1b\[[0-?]*[ -/]*[@-~]", "")
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string WindowsExecutablePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "Cloudflare", "Cloudflare WARP", "warp-cli.exe");

    private static async Task<string> RunAsync(string command, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var installedCli = WindowsExecutablePath;
        var executable = OperatingSystem.IsWindows()
            ? File.Exists(installedCli) ? installedCli : "warp-cli.exe"
            : "/bin/warp-cli";
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (command == "traffic-only")
        {
            start.ArgumentList.Add("mode");
            start.ArgumentList.Add("tunnel_only");
        }
        else
        {
            start.ArgumentList.Add(command);
        }
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить warp-cli.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        {
            throw new WarpCliNotFoundException(error);
        }

        using (process)
        {
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var errors = process.StandardError.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                var error = (await errors).Trim();
                var result = await output;
                if (process.ExitCode != 0)
                    throw new WarpCommandException(
                        $"WARP: команда {command} завершилась с кодом {process.ExitCode}. {DescribeStatus(result + "\n" + error)}");
                return command == "status" && error.Length != 0 ? result + "\n" + error : result;
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                if (!cancellation.IsCancellationRequested)
                    throw new InvalidOperationException($"WARP: команда {command} не ответила.");
                throw;
            }
        }
    }

    private sealed class WarpDnsLookupException(string message) : InvalidOperationException(message);

    private sealed class WarpCommandException(string message) : InvalidOperationException(message);

    private sealed class WarpCliNotFoundException(Exception inner)
        : InvalidOperationException("Команда warp-cli не найдена. Установите официальный клиент Cloudflare WARP.", inner);
}
