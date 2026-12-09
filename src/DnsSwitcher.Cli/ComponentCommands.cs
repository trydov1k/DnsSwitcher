using System.Diagnostics;
using System.Runtime.Versioning;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.Cli;

internal static class ComponentCommands
{
    public static async Task<int> RunAsync(string command, string action, CancellationToken cancellation)
    {
        if (command == "warp")
        {
            var warp = new WarpClient();
            switch (action)
            {
                case "status":
                    Console.WriteLine(await warp.ReadConnectionStatusAsync(cancellation) ?? "WARP не установлен.");
                    break;
                case "verify":
                    await warp.VerifyModeAsync(cancellation);
                    Console.WriteLine("WARP настроен в режиме Traffic only.");
                    break;
                case "traffic-only":
                    await warp.SetTrafficOnlyAsync(cancellation);
                    Console.WriteLine("Включён режим WARP Traffic only.");
                    break;
                case "start":
                    await warp.VerifyModeAsync(cancellation);
                    await warp.EnsureConnectedAsync(cancellation);
                    Console.WriteLine("WARP подключён.");
                    break;
                case "stop":
                    Console.WriteLine(await warp.DisconnectIfInstalledAsync(cancellation)
                        ? "WARP отключён." : "WARP не установлен.");
                    break;
            }
            return 0;
        }

        if (OperatingSystem.IsLinux())
            return await ZapretLinuxAsync(action, cancellation);
        if (OperatingSystem.IsWindows())
        {
            if (action == "test")
                throw new InvalidOperationException("На Windows тесты Zapret запускаются из DnsSwitcher Desktop.");
            var commandName = action == "status" ? "query" : action;
            var result = await ExecuteAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"),
                [commandName, "zapret"], cancellation);
            Console.WriteLine(result.Output.Trim());
            if (result.Code == 1060)
                Console.WriteLine("Служба Zapret не установлена.");
            return result.Code == 0 ? 0 : 1;
        }
        throw new PlatformNotSupportedException("Команды компонентов поддерживаются на Windows и Linux.");
    }

    [SupportedOSPlatform("linux")]
    private static async Task<int> ZapretLinuxAsync(string action, CancellationToken cancellation)
    {
        const string systemctl = "/usr/bin/systemctl";
        string? unit = null;
        foreach (var candidate in new[] { "zapret2.service", "zapret.service" })
        {
            var loaded = await ExecuteAsync(systemctl, ["show", "--property=LoadState", "--value", candidate], cancellation);
            if (loaded.Code != 0 && loaded.Output.Contains("bus", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(loaded.Output.Trim());
            if (loaded.Output.Trim() == "loaded")
            {
                unit = candidate;
                break;
            }
        }

        if (unit is null)
        {
            Console.WriteLine("Служба Zapret не найдена. Установите нативную версию bol-van для Linux.");
            return action == "status" ? 0 : 1;
        }

        if (action == "test")
        {
            ResolvedDns.RequireRoot();
            var active = await ExecuteAsync(systemctl, ["show", "--property=ActiveState", "--value", unit], cancellation);
            if (active.Code != 0 || active.Output.Trim() != "inactive")
                throw new InvalidOperationException($"Остановите {unit} перед диагностикой.");

            var modern = unit == "zapret2.service";
            var directory = modern ? "/opt/zapret2" : "/opt/zapret";
            var script = Path.Combine(directory, modern ? "blockcheck2.sh" : "blockcheck.sh");
            if (!File.Exists(script))
                throw new InvalidOperationException($"Сценарий диагностики не найден: {script}");
            var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = directory, UseShellExecute = false };
            start.ArgumentList.Add(script);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить диагностику Zapret.");
            await process.WaitForExitAsync(cancellation);
            return process.ExitCode == 0 ? 0 : 1;
        }

        if (action != "status")
        {
            ResolvedDns.RequireRoot();
            var change = await ExecuteAsync(systemctl, [action, unit], cancellation);
            if (change.Code != 0)
                throw new InvalidOperationException($"Не удалось выполнить {action} для {unit}. {change.Output.Trim()}");
        }

        var result = await ExecuteAsync(systemctl, ["show", "--property=ActiveState", "--value", unit], cancellation);
        var state = result.Output.Trim();
        Console.WriteLine($"{unit}: {state}");
        return result.Code == 0 && (action == "status" || state == (action == "start" ? "active" : "inactive")) ? 0 : 1;
    }

    private static async Task<(int Code, string Output)> ExecuteAsync(string command, string[] arguments,
        CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Не удалось запустить {command}.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, (await output) + (await errors));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            if (!process.HasExited)
                process.Kill();
            throw new TimeoutException($"Команда {command} не завершилась за 45 секунд.");
        }
    }
}
