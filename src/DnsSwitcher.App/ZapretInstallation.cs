using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using DnsSwitcher.Infrastructure;
using Microsoft.Win32;

namespace DnsSwitcher.App;

internal enum ZapretAction { Test, Enable, Disable }

internal sealed class ZapretInstallation
{
    private const string CurrentProcessName = "winws2";
    private const string LegacyProcessName = "winws";
    private static readonly Regex LocalVersion = new("^set \"LOCAL_VERSION=(?<version>[0-9.]+)\"\\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase);
    private static readonly Regex PausePrompt = new(@"Press any key|нажмите любую клавишу|\.\s*\.\s*\.", RegexOptions.IgnoreCase);
    private string TestScript => Path.Combine(DirectoryPath, "utils", "test zapret.ps1");
    private string ReportDirectory => Path.Combine(DirectoryPath, "utils", "test results");
    public string DirectoryPath { get; }
    public string Version { get; }
    private bool IsLegacy => Version == ZapretPackage.LegacyVersion;
    private string MenuPrompt => IsLegacy ? "Select option (0-12):" : "Select option (0-13):";
    private string StrategyPrompt => IsLegacy ? "Input option (0-" : "Select option (0-";

    public ZapretInstallation(string directory)
    {
        DirectoryPath = Path.GetFullPath(directory);
        var service = Path.Combine(DirectoryPath, "service.bat");
        Version = File.Exists(service) ? LocalVersion.Match(File.ReadAllText(service)).Groups["version"].Value : "";
        var executable = (IsLegacy ? LegacyProcessName : CurrentProcessName) + ".exe";
        if (Version is not (ZapretPackage.Version or ZapretPackage.LegacyVersion) ||
            !File.Exists(TestScript) || !File.Exists(Path.Combine(DirectoryPath, "bin", executable)))
            throw new InvalidOperationException($"Выберите папку распакованного zapret-discord-youtube {ZapretPackage.Version} или {ZapretPackage.LegacyVersion} с файлом service.bat.");
    }

    public static (bool Running, string? Strategy) ReadStatus()
    {
        Process[] processes = [.. Process.GetProcessesByName(CurrentProcessName),
            .. Process.GetProcessesByName(LegacyProcessName)];
        try
        {
            if (processes.Length == 0)
                return (false, null);

            const string prefix = "zapret: ";
            var title = processes.Select(ReadWindowTitle)
                .FirstOrDefault(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return (true, ReadRunningServiceStrategy() ?? title?[prefix.Length..]);
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static string? ReadRunningServiceStrategy()
    {
        using var service = new ServiceController("zapret");
        try
        {
            if (service.Status != ServiceControllerStatus.Running)
                return null;
        }
        catch (InvalidOperationException error) when (error.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return null;
        }

        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\zapret");
        return key?.GetValue("zapret-discord-youtube") as string;
    }

    private static string ReadWindowTitle(Process process)
    {
        try { return process.MainWindowTitle; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { return ""; }
    }

    private string[] Configurations() => Directory.GetFiles(DirectoryPath, "*.bat")
        .Select(Path.GetFileName).OfType<string>()
        .Where(name => !name.StartsWith("service", StringComparison.OrdinalIgnoreCase)).ToArray();

    public ZapretReport? LatestReport() => ReadReport(Reports().OrderByDescending(file => file.Value).FirstOrDefault().Key);

    private Dictionary<string, DateTime> Reports() => !Directory.Exists(ReportDirectory)
        ? new(StringComparer.OrdinalIgnoreCase)
        : Directory.EnumerateFiles(ReportDirectory, "test_results_*.txt")
            .ToDictionary(path => path, File.GetLastWriteTimeUtc, StringComparer.OrdinalIgnoreCase);

    private ZapretReport? ReadReport(string? path)
    {
        if (path is null)
            return null;
        var text = LocalFiles.ReadText(path);
        return new(File.GetLastWriteTimeUtc(path), text, ZapretReport.ReadStrategy(text, Configurations()));
    }

    public async Task<ZapretReport?> RunAsync(ZapretAction action, string? strategy)
    {
        var before = action == ZapretAction.Test ? Reports() : null;
        var arguments = new List<string> { "--zapret-admin", action.ToString(), DirectoryPath };
        if (strategy is not null)
            arguments.Add(strategy);
        await RunAsAdministratorAsync([..arguments]);

        if (before is null)
            return null;
        var latest = Reports().Where(file => !before.TryGetValue(file.Key, out var saved) || saved != file.Value)
            .OrderByDescending(file => file.Value).FirstOrDefault().Key;
        return ReadReport(latest) ?? throw new InvalidOperationException("Zapret не создал новый отчёт о тестировании.");
    }

    internal static async Task RunAsAdministratorAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить путь DnsSwitcher."))
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = true, Verb = "runas"
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить Zapret.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Операция Zapret завершилась с ошибкой. Подробности показаны в окне Zapret.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Подтверждение прав администратора отменено.", error);
        }

    }

    internal async Task RunElevatedAsync(ZapretAction action, string? strategy)
    {
        if (action == ZapretAction.Enable &&
            (strategy is null || !Configurations().Contains(strategy, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Конфигурация из отчёта отсутствует. Запустите тесты заново.");

        if (IsLegacy && IsCurrentProcessRunning())
            throw new InvalidOperationException("Сначала выключите Zapret 2.0.0 из его папки.");

        var current = ReadStatus();
        if (current.Running)
        {
            await RunServiceMenuAsync("2", null);
        }

        if (action == ZapretAction.Enable)
        {
            await RunServiceMenuAsync("1", strategy);
        }
        else if (action == ZapretAction.Test)
        {
            await RunTestsAsync();
        }
    }

    private static bool IsCurrentProcessRunning()
    {
        var processes = Process.GetProcessesByName(CurrentProcessName);
        foreach (var process in processes)
            process.Dispose();
        return processes.Length != 0;
    }

    private async Task RunServiceMenuAsync(string action, string? strategy)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            @"/d /c call .\service.bat admin 2>&1")
        {
            WorkingDirectory = DirectoryPath, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось открыть service.bat.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await ReadUntilAsync(process.StandardOutput, text => text.Contains(MenuPrompt), timeout.Token);
            await process.StandardInput.WriteLineAsync(action);
            if (strategy is not null)
            {
                var menu = await ReadUntilAsync(process.StandardOutput, text => text.Contains(StrategyPrompt), timeout.Token);
                var item = menu.Split('\n').Select(line => Regex.Match(line.Trim(), @"^(\d+)\.\s+(.+)$"))
                    .FirstOrDefault(match => match.Success && match.Groups[2].Value.Equals(strategy, StringComparison.OrdinalIgnoreCase));
                await process.StandardInput.WriteLineAsync(item?.Groups[1].Value ?? "0");
                if (item is null)
                    throw new InvalidOperationException("Запись конфигурации отсутствует в меню Zapret.");
            }

            // The upstream menu pauses after changing the service. A redirected pause can wait
            // on the console instead of the input pipe. Verify Windows state, then close the menu.
            var menuReady = ReadUntilAsync(process.StandardOutput,
                text => PausePrompt.IsMatch(text) || text.Contains(MenuPrompt), timeout.Token);
            try
            {
                await WaitForStateAsync(strategy, process, timeout.Token);
                await Task.WhenAny(menuReady, Task.Delay(TimeSpan.FromSeconds(3), timeout.Token));
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
                await process.WaitForExitAsync();
                try { await menuReady; }
                catch (InvalidOperationException) { /* The menu can be closed before emitting its final prompt. */ }
                catch (OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException)
        {
            throw new System.TimeoutException("Меню service.bat не завершило команду за две минуты.");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static async Task WaitForStateAsync(string? strategy, Process menu, CancellationToken cancellation)
    {
        while (!menu.HasExited)
        {
            if (strategy is null)
            {
                if (!ReadStatus().Running)
                    return;
            }
            else if (ReadStatus().Running &&
                string.Equals(ReadRunningServiceStrategy(), Path.GetFileNameWithoutExtension(strategy),
                    StringComparison.OrdinalIgnoreCase))
                return;

            await Task.Delay(250, cancellation);
        }

        throw new InvalidOperationException("Меню Zapret завершилось, но Windows не подтвердила новое состояние.");
    }

    private static async Task<string> ReadUntilAsync(StreamReader reader, Func<string, bool> ready, CancellationToken cancellation)
    {
        var buffer = new char[512];
        var output = new StringBuilder();
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellation);
            if (count == 0)
                break;

            output.Append(buffer, 0, count);
            var text = output.ToString();
            if (ready(text))
                return text;
        }

        throw new InvalidOperationException("service.bat завершился до ожидаемого пункта меню.");
    }

    private async Task RunTestsAsync()
    {
        const string command = """
            $env:NO_UPDATE_CHECK = '1'
            function Read-Host {
                param([string]$Prompt)
                if ($Prompt -eq 'Enter 1 or 2') { return '1' }
                if ($Prompt) { throw "Unexpected Zapret prompt: $Prompt" }
            }
            & (Join-Path $PWD 'utils\test zapret.ps1')
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = DirectoryPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить тесты Zapret.");
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Тесты Zapret завершились с кодом {process.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
    }
}
