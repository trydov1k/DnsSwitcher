using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DnsSwitcher.Infrastructure;

public sealed class WarpClient
{
    public async Task VerifyModeAsync(CancellationToken cancellation)
    {
        var settings = await RunAsync("settings", cancellation);
        if (!Regex.IsMatch(settings, @"\bTunnelOnly\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidOperationException("В Cloudflare One Client требуется режим Traffic only (TunnelOnly).");
    }

    public async Task EnsureConnectedAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            if (await IsConnectedAsync(deadline.Token))
                return;

            await RunAsync("connect", deadline.Token);
            while (!await IsConnectedAsync(deadline.Token))
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException("WARP не перешёл в состояние Connected за 40 секунд.");
        }
    }

    public async Task<bool> IsConnectedAsync(CancellationToken cancellation) =>
        IsConnected(await RunAsync("status", cancellation));

    internal static bool IsConnected(string output) =>
        output.Split('\n').Any(line =>
        {
            var value = line.Trim();
            return value.Equals("Connected", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("Status update: Connected", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("Status: Connected", StringComparison.OrdinalIgnoreCase);
        });

    private static async Task<string> RunAsync(string command, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var installedCli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Cloudflare", "Cloudflare WARP", "warp-cli.exe");
        var start = new ProcessStartInfo(File.Exists(installedCli) ? installedCli : "warp-cli.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(command);
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить warp-cli.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        {
            throw new InvalidOperationException("Команда warp-cli не найдена. Установите Cloudflare One Client.", error);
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
                    throw new InvalidOperationException($"WARP: команда {command} завершилась с ошибкой. {error}");
                return result;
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
}
