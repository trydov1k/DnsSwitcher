using System.Diagnostics;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal static class WarpInstaller
{
    private static readonly Uri Source = new("https://downloads.cloudflareclient.com/v1/download/windows/ga");

    public static async Task<bool> InstallIfMissingAsync(CancellationToken cancellation, bool fromSetup = false)
    {
        if (fromSetup ? File.Exists(WarpClient.WindowsExecutablePath) : await new WarpClient().IsInstalledAsync(cancellation))
            return false;

        var temporary = Directory.CreateTempSubdirectory("dnsswitcher-warp-");
        try
        {
            var installer = Path.Combine(temporary.FullName, "Cloudflare_WARP.msi");
            await DependencyDownload.SaveAsync(Source, installer, 256 * 1024 * 1024, cancellation, sameHostOnly: true);

            // Hold the MSI open for reading so it cannot change between verification and installation.
            using var package = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
            await VerifyPublisherAsync(installer, cancellation);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.SystemDirectory
            };
            start.ArgumentList.Add("/i");
            start.ArgumentList.Add(installer);
            start.ArgumentList.Add("/norestart");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось открыть установщик WARP.");
            await process.WaitForExitAsync();
            if (process.ExitCode == 3010)
                return true;
            if (process.ExitCode == 1602)
                throw new InvalidOperationException("Установка WARP отменена.");
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Установщик WARP завершился с кодом {process.ExitCode}.");

            return false;
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static async Task VerifyPublisherAsync(string installer, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory
        };
        start.Environment["DNSSWITCHER_WARP_MSI"] = installer;
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command" })
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add("""
            $signature = Get-AuthenticodeSignature -LiteralPath $env:DNSSWITCHER_WARP_MSI
            if ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -eq 'Cloudflare, Inc.') { exit 0 }
            exit 1
            """);

        using var verifier = Process.Start(start) ?? throw new InvalidOperationException("Не удалось проверить подпись WARP.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await verifier.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!verifier.HasExited)
                verifier.Kill();
            cancellation.ThrowIfCancellationRequested();
            throw new TimeoutException("Windows не подтвердила подпись установщика WARP за 60 секунд.");
        }

        if (verifier.ExitCode != 0)
            throw new InvalidDataException("Windows не подтвердила доверенную подпись Cloudflare у установщика WARP.");
    }
}
