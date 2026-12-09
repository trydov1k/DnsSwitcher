using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.Cli;

[SupportedOSPlatform("linux")]
internal sealed class ResolvedDns(string name, int index, string stateDirectory = "/run/dnsswitcher",
    Func<string[], CancellationToken, Task<string>>? command = null)
{
    private readonly string link = index.ToString(CultureInfo.InvariantCulture);
    private readonly Func<string[], CancellationToken, Task<string>> run = command ?? RunAsync;
    private string JournalPath => Path.Combine(stateDirectory, link + ".json");

    [DllImport("libc")]
    private static extern uint geteuid();

    public static void RequireRoot()
    {
        if (geteuid() != 0)
            throw new InvalidOperationException("Для переключения DNS на Linux запустите команду через sudo.");
    }

    public async Task<string[]> ReadAsync(CancellationToken cancellation)
    {
        var result = await run(["dns", link], cancellation);
        var separator = result.IndexOf("):", StringComparison.Ordinal);
        if (!result.StartsWith($"Link {link} ({name}):", StringComparison.Ordinal) || separator < 0)
            throw new InvalidOperationException("Интерфейс изменился или systemd-resolved вернул неожиданный ответ.");

        return result[(separator + 2)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task ApplyAsync(NetworkBinding network, IPAddress address, CancellationToken cancellation)
    {
        using var operation = Lock();
        var snapshot = ReadJournal();
        var current = await ReadAsync(cancellation);
        if (snapshot is not null && !Matches(snapshot, current))
            throw new InvalidOperationException("DNS изменился извне. Выполните disconnect и повторите подключение.");
        var desired = new[] { address.ToString() }.Concat(current.Where(IsIPv6)).ToArray();
        if (current.SequenceEqual(desired))
            return;

        if (!network.IsCurrent())
            throw new InvalidOperationException("Сетевое подключение изменилось. Повторите команду.");
        cancellation.ThrowIfCancellationRequested();

        var pending = new SavedDns(name, snapshot?.Original ?? current, current, desired);
        WriteJournal(pending);
        try { await SetAndConfirmAsync(desired); }
        catch (Exception error)
        {
            try
            {
                var actual = await ReadAsync(CancellationToken.None);
                if (actual.SequenceEqual(desired))
                    await SetAndConfirmAsync(current);
                else if (!actual.SequenceEqual(current))
                    throw new InvalidOperationException("Параметры DNS изменились извне.");
                if (snapshot is null)
                    File.Delete(JournalPath);
                else
                    WriteJournal(snapshot);
            }
            catch (Exception recovery)
            {
                throw new InvalidOperationException($"{error.Message} Восстановление DNS не подтверждено. {recovery.Message}", error);
            }
            throw;
        }
        WriteJournal(pending with { Previous = desired });
    }

    public async Task<bool> RestoreAsync(CancellationToken cancellation)
    {
        using var operation = Lock();
        var snapshot = ReadJournal();
        if (snapshot is null)
            return false;

        var current = await ReadAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (!Matches(snapshot, current))
        {
            File.Delete(JournalPath);
            throw new InvalidOperationException("DNS или интерфейс изменились извне. Текущие параметры сохранены.");
        }
        if (!current.SequenceEqual(snapshot.Original))
            await SetAndConfirmAsync(snapshot.Original);
        File.Delete(JournalPath);
        return true;
    }

    public async Task RunTrialAsync(NetworkBinding network, Func<Func<IPAddress, Task>, Task<bool>> trial,
        CancellationToken cancellation)
    {
        using var operation = Lock();
        var snapshot = ReadJournal();
        var initial = await ReadAsync(cancellation);
        if (snapshot is not null && !Matches(snapshot, initial))
            throw new InvalidOperationException("DNS изменился извне. Выполните disconnect и повторите проверку.");

        var active = initial;
        var pending = initial;
        var changed = false;
        var keep = false;
        try
        {
            keep = await trial(async address =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (!network.IsCurrent() || !(await ReadAsync(cancellation)).SequenceEqual(active))
                    throw new InvalidOperationException("Сетевое подключение или список DNS изменились во время проверки.");

                pending = new[] { address.ToString() }.Concat(initial.Where(IsIPv6)).ToArray();
                if (active.SequenceEqual(pending))
                    return;

                WriteJournal(new SavedDns(name, snapshot?.Original ?? initial, active, pending));
                changed = true;
                await SetAndConfirmAsync(pending);
                active = pending;
                WriteJournal(new SavedDns(name, snapshot?.Original ?? initial, active, active));
            });
        }
        finally
        {
            if (changed && !keep)
            {
                var current = await ReadAsync(CancellationToken.None);
                if (!current.SequenceEqual(active) && !current.SequenceEqual(pending) && !current.SequenceEqual(initial))
                    throw new InvalidOperationException("DNS изменился извне. Текущие параметры сохранены.");
                if (!current.SequenceEqual(initial))
                    await SetAndConfirmAsync(initial);
                if (snapshot is null)
                    File.Delete(JournalPath);
                else
                    WriteJournal(snapshot);
            }
        }
    }

    private async Task SetAndConfirmAsync(string[] servers)
    {
        await run(["dns", link, .. servers.DefaultIfEmpty("")], CancellationToken.None);
        if (!(await ReadAsync(CancellationToken.None)).SequenceEqual(servers))
            throw new InvalidOperationException("systemd-resolved не подтвердил список DNS-серверов.");
    }

    private FileStream Lock()
    {
        var directory = Directory.CreateDirectory(stateDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            (File.GetUnixFileMode(directory.FullName) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new IOException("Папка состояния DNS должна быть доступна для записи только владельцу.");

        var file = new FileStream(Path.Combine(stateDirectory, link + ".lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            file.Lock(0, 1);
            return file;
        }
        catch (IOException error)
        {
            file.Dispose();
            throw new InvalidOperationException("Другая операция DNS уже выполняется для этого интерфейса.", error);
        }
    }

    private SavedDns? ReadJournal() => File.Exists(JournalPath)
        ? JsonSerializer.Deserialize<SavedDns>(LocalFiles.ReadText(JournalPath))
            ?? throw new InvalidDataException("Сохранённое состояние DNS повреждено.")
        : null;

    private void WriteJournal(SavedDns state) => LocalFiles.Save(JournalPath, JsonSerializer.Serialize(state));

    private bool Matches(SavedDns snapshot, string[] current) => snapshot.Interface == name &&
        (current.SequenceEqual(snapshot.Previous) || current.SequenceEqual(snapshot.Desired) ||
         current.SequenceEqual(snapshot.Original));

    private static bool IsIPv6(string server)
    {
        var address = server.Split('#', 2)[0].Split('%', 2)[0];
        if (address.StartsWith('['))
            address = address[1..].Split(']', 2)[0];
        return IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
    }

    private static async Task<string> RunAsync(string[] arguments, CancellationToken cancellation)
    {
        const string executable = "/usr/bin/resolvectl";
        if (!File.Exists(executable))
            throw new InvalidOperationException("Для Linux требуется установленный и запущенный systemd-resolved (resolvectl).");

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["LC_ALL"] = "C";
        start.Environment["SYSTEMD_COLORS"] = "0";
        start.ArgumentList.Add("--no-pager");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить resolvectl.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            var message = (await errors).Trim();
            var result = await output;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Не удалось изменить или прочитать DNS через systemd-resolved. {message}");
            return result;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            cancellation.ThrowIfCancellationRequested();
            throw new TimeoutException("systemd-resolved не ответил за 10 секунд.");
        }
    }

    private sealed record SavedDns(string Interface, string[] Original, string[] Previous, string[] Desired);
}
