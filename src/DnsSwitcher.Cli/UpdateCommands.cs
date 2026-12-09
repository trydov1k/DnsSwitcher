using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DnsSwitcher.Infrastructure;
using Microsoft.Win32;

namespace DnsSwitcher.Cli;

internal static class UpdateCommands
{
    private const string LinuxDesktopDirectory = "/opt/dnsswitcher/";
    private const string Inventory = ".dnsswitcher-server";

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellation)
    {
        if (args is not ["update"] and not ["update", "--install-desktop", _])
            throw new ArgumentException("Использование: dnsswitcher update");

        var edition = GetEdition();
        var updates = new ReleaseUpdates();
        var offered = await updates.CheckAsync(edition, cancellation);
        if (args is ["update", "--install-desktop", var expected])
        {
            if (!OperatingSystem.IsLinux() || edition != UpdateEdition.LinuxDesktop)
                throw new InvalidOperationException("Этот режим предназначен для установленной редакции Linux Desktop.");
            ResolvedDns.RequireRoot();
            if (offered?.Version.ToString(3) != expected)
                throw new InvalidOperationException("Релиз GitHub изменился. Откройте приложение и повторите проверку.");
            await InstallLinuxAsync(updates, offered, edition, cancellation);
            return 0;
        }

        if (offered is null)
        {
            Console.WriteLine("Доступного обновления для этой редакции нет.");
            return 0;
        }
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
            throw new InvalidOperationException("Для подтверждения обновления запустите команду в терминале.");

        Console.Write($"Доступна версия {offered.Version.ToString(3)}. Установить? [y/N] ");
        if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
            return 0;

        if (OperatingSystem.IsWindows())
            await updates.StartWindowsSetupAsync(offered, cancellation);
        else if (OperatingSystem.IsLinux())
            await InstallLinuxAsync(updates, offered, edition, cancellation);
        return 0;
    }

    private static UpdateEdition GetEdition()
    {
        if (OperatingSystem.IsWindows())
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DnsSwitcher") +
                Path.DirectorySeparatorChar;
            if (!string.Equals(AppContext.BaseDirectory, installed, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Обновление доступно из установленного DnsSwitcher.");
            using var registry = Registry.LocalMachine.OpenSubKey(@"Software\DnsSwitcher");
            return registry?.GetValue("Edition") switch
            {
                "Desktop" => UpdateEdition.WindowsDesktop,
                "Server" => UpdateEdition.WindowsServer,
                _ => throw new InvalidOperationException("Не удалось определить установленную редакцию DnsSwitcher.")
            };
        }
        if (OperatingSystem.IsLinux())
            return AppContext.BaseDirectory == LinuxDesktopDirectory ? UpdateEdition.LinuxDesktop : UpdateEdition.LinuxServer;
        throw new PlatformNotSupportedException();
    }

    [SupportedOSPlatform("linux")]
    private static async Task InstallLinuxAsync(ReleaseUpdates updates, ReleaseUpdate release, UpdateEdition edition,
        CancellationToken cancellation)
    {
        if (edition == UpdateEdition.LinuxDesktop)
            ResolvedDns.RequireRoot();

        var temporary = Directory.CreateTempSubdirectory("dnsswitcher-update-");
        try
        {
            var path = await updates.DownloadAsync(release, temporary.FullName, cancellation);
            if (edition == UpdateEdition.LinuxServer)
            {
                InstallServer(path, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
                return;
            }

            var start = new ProcessStartInfo("/usr/bin/apt-get") { UseShellExecute = false };
            start.Environment["DEBIAN_FRONTEND"] = "noninteractive";
            start.ArgumentList.Add("install");
            start.ArgumentList.Add("--yes");
            start.ArgumentList.Add(path);
            // apt may drop privileges to read a local package. Only allow access to the verified package.
            File.SetUnixFileMode(temporary.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            using var apt = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить apt-get.");
            await apt.WaitForExitAsync();
            if (apt.ExitCode != 0)
                throw new InvalidOperationException($"apt-get завершился с кодом {apt.ExitCode}.");
            Console.WriteLine($"DnsSwitcher обновлён до {release.Version.ToString(3)}.");
        }
        finally { temporary.Delete(recursive: true); }
    }

    [SupportedOSPlatform("linux")]
    private static void InstallServer(string archive, string installed)
    {
        VerifyServerDirectory(installed);
        var parent = Path.GetDirectoryName(installed)!;
        var previous = Path.Combine(parent, $".dnsswitcher-previous-{Guid.NewGuid():N}");
        using var operation = new FileStream(installed + ".update.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        operation.Lock(0, 1);
        Directory.CreateDirectory(previous, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var swapped = false;
        try
        {
            using var stream = File.OpenRead(archive);
            using var input = new GZipStream(stream, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(input, previous, overwriteFiles: false);
            VerifyServerDirectory(previous);
            File.SetUnixFileMode(previous, File.GetUnixFileMode(installed));
            if (RenameExchange(-100, installed, -100, previous, 2) != 0)
                throw new IOException($"Не удалось атомарно заменить папку: errno {Marshal.GetLastPInvokeError()}.");
            swapped = true;
            Console.WriteLine($"DnsSwitcher обновлён. Предыдущая сборка сохранена в {previous}.");
        }
        finally
        {
            if (!swapped)
                Directory.Delete(previous, recursive: true);
        }
    }

    private static void VerifyServerDirectory(string directory)
    {
        var manifest = Path.Combine(directory, Inventory);
        if (!File.Exists(manifest) || !File.Exists(Path.Combine(directory, "dnsswitcher")) ||
            new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            !File.ReadLines(manifest).Order(StringComparer.Ordinal).SequenceEqual(
                Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal)))
            throw new InvalidOperationException("Распакуйте Linux Server в отдельную папку, содержащую только файлы сборки.");
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameExchange(int firstDirectory, string first, int secondDirectory, string second, uint flags);
}
