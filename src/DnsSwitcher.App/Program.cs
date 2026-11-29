using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var instance = new Mutex(true, @"Local\DnsSwitcher.Tray", out var created);
        if (!created)
            return;

        ApplicationConfiguration.Initialize();
        try
        {
            using var tray = new TrayApplication(LocalFiles.Initialize());
            Application.Run(tray);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "DnsSwitcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal sealed class TrayApplication : ApplicationContext
{
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon icon;
    private readonly ToolStripMenuItem status = new("DNS") { Enabled = false };
    private readonly ToolStripMenuItem check;
    private readonly ToolStripMenuItem enable;
    private readonly ToolStripMenuItem disable;
    private readonly ToolStripMenuItem cancel;
    private readonly ToolStripMenuItem preferences;
    private readonly ToolStripMenuItem exit;
    private readonly StatusWindow results = new();
    private UserSettings settings;
    private CancellationTokenSource? operation;
    private string? adapterName;
    private bool writing;

    public TrayApplication(UserSettings settings)
    {
        this.settings = settings;
        check = new("Проверить DNS", null, async (_, _) => await RunAsync(Operation.Check));
        enable = new("Вкл", null, async (_, _) => await RunAsync(Operation.Enable));
        disable = new("Выкл", null, async (_, _) => await RunAsync(Operation.Disable));
        cancel = new("Отменить замер", null, (_, _) => operation?.Cancel());
        preferences = new("Настройки", null, (_, _) => EditSettings());
        var folder = new ToolStripMenuItem("Открыть папку конфигурации", null, (_, _) => OpenDirectory());
        exit = new("Выход", null, (_, _) => ExitThread());
        menu.Items.AddRange([status, new ToolStripSeparator(), check, enable, disable, cancel,
            new ToolStripSeparator(), preferences, folder, exit]);
        menu.Opening += (_, _) =>
        {
            RefreshState();
            UpdateMenu();
        };
        icon = new NotifyIcon
        {
            Icon = SystemIcons.Application, Text = "DnsSwitcher", ContextMenuStrip = menu, Visible = true
        };
        icon.DoubleClick += (_, _) =>
        {
            if (this.settings.AdapterId is null && operation is null)
                EditSettings();
            else
                ShowResults();
        };

        RefreshState();
        UpdateMenu();
        if (settings.AdapterId is null)
        {
            var firstRun = new System.Windows.Forms.Timer { Interval = 1 };
            firstRun.Tick += (_, _) =>
            {
                firstRun.Dispose();
                EditSettings();
            };
            firstRun.Start();
        }
    }

    private async Task RunAsync(Operation action)
    {
        if (operation is not null)
            return;

        using var lifetime = new CancellationTokenSource();
        operation = lifetime;
        writing = action == Operation.Disable;
        try
        {
            UpdateMenu();
            if (action == Operation.Disable)
            {
                await DisableAsync(lifetime.Token);
                return;
            }

            if (settings.AdapterId is not { } id)
                return;

            var resolvers = Configuration.ReadResolvers(LocalFiles.ReadText(LocalFiles.DnsPath));
            var domains = Configuration.ReadDomains(LocalFiles.ReadText(LocalFiles.SitesPath));
            var network = NetworkBinding.Capture(id);
            using var disconnected = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            void CheckNetwork(object? sender, EventArgs args)
            {
                try
                {
                    if (!network.IsCurrent())
                        disconnected.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // An in-flight network event can finish after unsubscription.
                }
            }

            var invalidated = false;
            ResolverResult[] report;
            results.SetNote("Выполняется замер…");
            if (action == Operation.Check)
                ShowResults();
            NetworkChange.NetworkAddressChanged += CheckNetwork;
            try
            {
                report = await new Benchmark(new NetworkProbe(network))
                    .RunAsync(resolvers, domains, settings.UseDoh, disconnected.Token, dnsOnly: settings.AutoConnectWarp);
            }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested && disconnected.IsCancellationRequested)
            {
                invalidated = true;
                report = [];
            }
            finally
            {
                NetworkChange.NetworkAddressChanged -= CheckNetwork;
            }

            lifetime.Token.ThrowIfCancellationRequested();
            if (invalidated || disconnected.IsCancellationRequested || !network.IsCurrent())
                throw new InvalidOperationException("Подключение изменилось. Повторите замер.");

            var winner = report.FirstOrDefault(item => item.Eligible);
            results.LoadReport(adapterName ?? id.ToString(), report, dnsOnly: settings.AutoConnectWarp);
            if (winner is null)
            {
                ShowResults();
                return;
            }

            if (settings.AutoConnectWarp)
            {
                ShowResults();
                if (action == Operation.Check)
                    await CheckWithWarpAsync(report, lifetime.Token);
                else
                    await EnableWithWarpAsync(network, report, lifetime.Token);
                return;
            }

            if (action == Operation.Check)
                return;

            await ApplyAsync("apply", [id.ToString(), winner.Resolver.Address.ToString(),
                winner.Template?.AbsoluteUri ?? "null", network.Fingerprint]);
            results.SetNote($"Назначен DNS {winner.Resolver.Address}.");
            Notify($"Назначен DNS {winner.Resolver.Address}.");
        }
        catch (OperationCanceledException)
        {
            results.SetNote("Замер отменён.");
            Notify("Замер отменён.");
        }
        catch (Exception error)
        {
            results.SetNote(error.Message);
            MessageBox.Show(error.Message, "DnsSwitcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            writing = false;
            operation = null;
            RefreshState();
            UpdateMenu();
        }
    }

    private async Task DisableAsync(CancellationToken cancellation)
    {
        var summaries = new List<string>();
        var errors = new List<string>();
        try
        {
            if (await new WarpClient().DisconnectIfInstalledAsync(cancellation))
                summaries.Add("WARP отключён.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            errors.Add($"Не удалось отключить WARP. {error.Message}");
        }

        if (settings.AdapterId is { } id && adapterName is not null)
        {
            try
            {
                var journal = SwitchJournal.Read();
                if (journal.Pending is not null || journal.Trial is not null ||
                    !WindowsDns.Read(id).Matches(DnsState.Automatic))
                    await ApplyAsync("reset", [id.ToString()]);

                summaries.Add("IPv4 DNS в автоматическом режиме.");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                errors.Add($"Не удалось сбросить IPv4 DNS. {error.Message}");
            }
        }

        if (errors.Count != 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, summaries.Concat(errors)));

        var message = summaries.Count == 0 ? "Активных настроек DnsSwitcher или WARP нет."
            : string.Join(" ", summaries);
        results.SetNote(message);
        Notify(message);
    }

    private async Task CheckWithWarpAsync(ResolverResult[] report, CancellationToken cancellation)
    {
        var warp = new WarpClient();
        await warp.VerifyModeAsync(cancellation);
        await ConnectWarpAsync(warp, "Ожидаем подключения Cloudflare WARP", cancellation);
        var probe = new NetworkProbe();
        var passed = 0;
        foreach (var candidate in report.Where(candidate => candidate.Eligible))
        {
            if (await CheckWarpCandidateAsync(warp, probe, candidate, cancellation))
                passed++;
        }

        results.SetNote($"Проверка с WARP завершена. Подходящих DNS: {passed}.");
    }

    private async Task ConnectWarpAsync(WarpClient warp, string stage, CancellationToken cancellation)
    {
        results.SetNote($"{stage}…");
        await warp.EnsureConnectedAsync(cancellation, status => results.SetNote($"{stage} · {status}"));
    }

    private async Task<bool> CheckWarpCandidateAsync(WarpClient warp, NetworkProbe probe, ResolverResult candidate,
        CancellationToken cancellation)
    {
        var available = true;
        foreach (var site in candidate.Sites)
        {
            var address = candidate.Resolver.Address;
            results.SetNote($"DNS {address} · проверяем {site.Domain} с WARP…");
            var error = await probe.CheckSiteAsync(candidate.Resolver, candidate.Template, site.Domain, [], cancellation);
            results.RecordWarpResult(candidate, site.Domain, error);
            available &= error is null;
        }

        if (!await warp.IsConnectedAsync(cancellation))
            throw new InvalidOperationException("WARP отключился во время проверки.");
        results.MarkWarpCandidate(candidate, available);
        return available;
    }

    private async Task EnableWithWarpAsync(NetworkBinding network, ResolverResult[] report, CancellationToken cancellation)
    {
        var warp = new WarpClient();
        await warp.VerifyModeAsync(cancellation);
        await using var trial = await DnsTrialSession.StartAsync(network, cancellation);
        var connected = false;
        var throughWindows = new NetworkProbe();

        ResolverResult? winner;
        try
        {
            winner = await CandidateSelection.TryInRankOrderAsync(report, async (candidate, token) =>
            {
                var address = candidate.Resolver.Address;
                results.SetNote($"Назначаем для проверки DNS {address}…");
                await trial.ApplyAsync(candidate);
                token.ThrowIfCancellationRequested();
                if (!connected)
                {
                    await ConnectWarpAsync(warp, "Ожидаем подключения Cloudflare WARP", token);
                    connected = true;
                }
                else if (!await warp.IsConnectedAsync(token))
                {
                    throw new InvalidOperationException("WARP отключился во время проверки.");
                }

                return await CheckWarpCandidateAsync(warp, throughWindows, candidate, token);
            }, cancellation);

            cancellation.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            try
            {
                await trial.RevertAsync();
            }
            catch (Exception rollbackError)
            {
                throw new InvalidOperationException($"{error.Message} Восстановление DNS не подтверждено: {rollbackError.Message}", error);
            }

            throw;
        }

        if (winner is null)
        {
            await trial.RevertAsync();
            const string message = "С WARP ни один DNS не прошёл проверку всех доменов. Предыдущие настройки DNS восстановлены.";
            results.SetNote(message);
            Notify(message);
            return;
        }

        await trial.KeepAsync();
        var success = $"Назначен DNS {winner.Resolver.Address}. Все домены прошли проверку с WARP.";
        results.SetNote(success);
        Notify(success);
    }

    private async Task ApplyAsync(string command, string[] arguments)
    {
        writing = true;
        UpdateMenu();
        var launch = AdminLaunch();
        launch.ArgumentList.Add(command);
        foreach (var argument in arguments)
            launch.ArgumentList.Add(argument);

        using var child = StartAdmin(launch);
        await child.WaitForExitAsync();
        if (child.ExitCode != 0)
            throw new InvalidOperationException(AdminError(child.ExitCode));
    }

    internal static ProcessStartInfo AdminLaunch() =>
        new(Path.Combine(AppContext.BaseDirectory, "DnsSwitcher.Admin.exe"))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        };

    internal static Process StartAdmin(ProcessStartInfo launch)
    {
        try
        {
            return Process.Start(launch) ?? throw new InvalidOperationException("Команда DNS не запущена.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Запрос на повышение прав отклонён.", error);
        }
    }

    internal static string AdminError(int status) => status switch
    {
        3 => "Windows не применила запрошенный режим DNS. Предыдущие настройки восстановлены.",
        4 => "Подключение или настройка DNS изменились. Повторите замер.",
        5 => "Для настройки DNS требуются права администратора.",
        6 => "Другая операция DNS ещё выполняется.",
        7 => "Не удалось подтвердить восстановление настроек DNS. Повторите операцию с повышением прав.",
        8 => "Сначала выключите DNS, назначенный приложением на прежнем адаптере.",
        9 => "Настройки DNS изменены извне. Текущая конфигурация сохранена.",
        _ => "Не удалось изменить настройки DNS."
    };

    private void EditSettings()
    {
        try
        {
            using var window = new SettingsWindow(settings, SavePreferences);
            window.ShowDialog();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Настройки DnsSwitcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        RefreshState();
        UpdateMenu();
    }

    private void SavePreferences(Guid adapter, bool useDoh, bool autoRun, bool autoConnectWarp)
    {
        if (adapter != settings.AdapterId && SwitchJournal.Read().Applied is { } prior &&
            NetworkBinding.List().Any(item => item.Id == prior.Adapter) &&
            WindowsDns.Read(prior.Adapter).Matches(prior.State))
            throw new InvalidOperationException("Сначала нажмите «Выкл» для прежнего адаптера.");

        var previous = StartupRegistration.IsEnabled();
        StartupRegistration.SetEnabled(autoRun);
        try
        {
            var updated = settings with { AdapterId = adapter, UseDoh = useDoh, AutoConnectWarp = autoConnectWarp };
            LocalFiles.SaveSettings(updated);
            settings = updated;
        }
        catch
        {
            StartupRegistration.SetEnabled(previous);
            throw;
        }
    }

    private void RefreshState()
    {
        adapterName = NetworkBinding.List().FirstOrDefault(item => item.Id == settings.AdapterId)?.Name;
        if (settings.AdapterId is not { } id || adapterName is null)
        {
            status.Text = "Выберите сетевой адаптер";
            return;
        }

        try
        {
            var actual = WindowsDns.Read(id);
            var journal = SwitchJournal.Read();
            status.Text = $"{adapterName}: {actual.Describe()}" +
                (journal.Pending is null && journal.Trial is null ? "" : " · незавершённое переключение");
        }
        catch (Exception error)
        {
            status.Text = $"{adapterName}: {error.Message}";
        }
    }

    private void UpdateMenu()
    {
        var idle = operation is null;
        check.Enabled = enable.Enabled = idle && adapterName is not null;
        disable.Enabled = idle;
        cancel.Visible = !idle && !writing;
        preferences.Enabled = exit.Enabled = idle;
    }

    private void Notify(string message) =>
        icon.ShowBalloonTip(4000, "DnsSwitcher", message, ToolTipIcon.Info);

    private void ShowResults()
    {
        if (!results.Visible)
            results.Show();
        results.Activate();
    }

    private static void OpenDirectory()
    {
        try
        {
            Directory.CreateDirectory(LocalFiles.UserDirectory);
            Process.Start(new ProcessStartInfo(LocalFiles.UserDirectory) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "DnsSwitcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
            results.Dispose();
        }
        base.Dispose(disposing);
    }

    private enum Operation { Check, Enable, Disable }
}
