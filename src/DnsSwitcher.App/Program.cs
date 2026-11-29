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
    private readonly Icon applicationIcon = LoadIcon("dns-on.ico", SystemInformation.IconSize);
    private readonly Icon trayOnIcon = LoadIcon("dns-on.ico", SystemInformation.SmallIconSize);
    private readonly Icon trayOffIcon = LoadIcon("dns-off.ico", SystemInformation.SmallIconSize);
    private readonly ToolStripMenuItem adapter = new() { Enabled = false };
    private readonly ToolStripMenuItem status = new() { Enabled = false };
    private readonly ToolStripMenuItem enable;
    private readonly ToolStripMenuItem disable;
    private readonly ToolStripMenuItem exit;
    private readonly StatusWindow results;
    private UserSettings settings;
    private CancellationTokenSource? operation;
    private string? adapterName;
    private string dnsStatus = "";
    private string? warpStatus;
    private CancellationTokenSource? statusRefresh;
    private bool writing;
    private bool editingSettings;

    public TrayApplication(UserSettings settings)
    {
        this.settings = settings;
        results = new(() => RunAsync(Operation.Check), EditSettings, OpenDirectory, () => operation?.Cancel())
        {
            Icon = applicationIcon
        };
        enable = new("Подключить", null, async (_, _) => await RunAsync(Operation.Enable));
        disable = new("Отключить", null, async (_, _) => await RunAsync(Operation.Disable));
        exit = new("Выход", null, (_, _) => ExitThread());
        menu.Items.AddRange([adapter, status, new ToolStripSeparator(), enable, disable, exit]);
        menu.Opening += async (_, _) =>
        {
            warpStatus = "проверка…";
            RefreshState();
            UpdateControls();
            await RefreshWarpStatusAsync();
        };
        menu.Closed += (_, _) => statusRefresh?.Cancel();
        icon = new NotifyIcon
        {
            Icon = trayOffIcon, Text = "DnsSwitcher", ContextMenuStrip = menu
        };
        icon.MouseClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
                ShowResults();
        };

        RefreshState();
        icon.Visible = true;
        UpdateControls();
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
        if (operation is not null || editingSettings)
            return;

        using var lifetime = new CancellationTokenSource();
        operation = lifetime;
        writing = action == Operation.Disable;
        try
        {
            UpdateControls();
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
                if (action == Operation.Enable)
                    Notify("Подходящих DNS нет. Результаты доступны в главном окне.", ToolTipIcon.Warning);
                return;
            }

            if (settings.AutoConnectWarp)
            {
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
            if (action == Operation.Enable)
                Notify("Не удалось подключиться. Подробности доступны в главном окне.", ToolTipIcon.Warning);
            else if (action == Operation.Disable)
                MessageBox.Show(error.Message, "DnsSwitcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (action == Operation.Check)
            {
                writing = true;
                UpdateControls();
                try
                {
                    if (await new WarpClient().DisconnectIfInstalledAsync(CancellationToken.None))
                        results.AppendNote("WARP отключён.");
                }
                catch (Exception error)
                {
                    results.AppendNote($"Не удалось отключить WARP. {error.Message}");
                }
            }

            writing = false;
            operation = null;
            RefreshState();
            UpdateControls();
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
        UpdateControls();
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
        if (operation is not null || editingSettings)
            return;

        editingSettings = true;
        UpdateControls();
        try
        {
            using var window = new SettingsWindow(settings, SavePreferences) { Icon = applicationIcon };
            window.ShowDialog(results.Visible ? results : null);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Настройки DnsSwitcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            editingSettings = false;
            RefreshState();
            UpdateControls();
        }
    }

    private void SavePreferences(Guid adapter, bool useDoh, bool autoRun, bool autoConnectWarp)
    {
        if (adapter != settings.AdapterId && SwitchJournal.Read().Applied is { } prior &&
            NetworkBinding.List().Any(item => item.Id == prior.Adapter) &&
            WindowsDns.Read(prior.Adapter).Matches(prior.State))
            throw new InvalidOperationException("Сначала нажмите «Отключить» для прежнего адаптера.");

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
        adapter.Text = adapterName is null ? "Адаптер не выбран" : $"Адаптер: {adapterName}";
        status.ToolTipText = null;
        dnsStatus = "—";
        var connected = false;
        if (settings.AdapterId is { } id && adapterName is not null)
        {
            try
            {
                var actual = WindowsDns.Read(id);
                var journal = SwitchJournal.Read();
                connected = journal.IsAppliedTo(id, actual);
                dnsStatus = actual.Describe() +
                    (journal.Pending is null && journal.Trial is null ? "" : " · незавершённое переключение");
            }
            catch (Exception error)
            {
                dnsStatus = "статус недоступен";
                status.ToolTipText = error.Message;
            }
        }
        var trayIcon = connected ? trayOnIcon : trayOffIcon;
        if (icon.Icon != trayIcon)
            icon.Icon = trayIcon;
        UpdateStatusText();
    }

    private static Icon LoadIcon(string resourceName, Size size)
    {
        using var stream = typeof(TrayApplication).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Не удалось загрузить иконку {resourceName}.");
        return new Icon(stream, size);
    }

    private async Task RefreshWarpStatusAsync()
    {
        statusRefresh?.Cancel();
        using var request = new CancellationTokenSource();
        statusRefresh = request;
        try
        {
            var current = await new WarpClient().ReadConnectionStatusAsync(request.Token);
            if (!request.IsCancellationRequested)
            {
                warpStatus = current;
                UpdateStatusText();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested)
            {
                warpStatus = "статус недоступен";
                UpdateStatusText();
            }
        }
        finally
        {
            if (statusRefresh == request)
                statusRefresh = null;
        }
    }

    private void UpdateStatusText() => status.Text = warpStatus is null
        ? $"DNS: {dnsStatus}" : $"DNS: {dnsStatus} · WARP: {warpStatus}";

    private void UpdateControls()
    {
        var idle = operation is null && !editingSettings;
        var canCheck = idle && adapterName is not null;
        enable.Enabled = canCheck;
        disable.Enabled = exit.Enabled = idle;
        results.UpdateActions(canCheck, idle, operation is not null && !writing);
    }

    private void Notify(string message, ToolTipIcon kind = ToolTipIcon.Info) =>
        icon.ShowBalloonTip(4000, "DnsSwitcher", message, kind);

    private void ShowResults()
    {
        if (!results.Visible)
            results.Show();
        if (results.WindowState == FormWindowState.Minimized)
            results.WindowState = FormWindowState.Normal;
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
            statusRefresh?.Cancel();
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
            results.Dispose();
            trayOnIcon.Dispose();
            trayOffIcon.Dispose();
            applicationIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    private enum Operation { Check, Enable, Disable }
}
