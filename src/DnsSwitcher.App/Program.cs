using System.Diagnostics;
using System.Net.NetworkInformation;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--setup-zapret" or "--setup-warp"])
        {
            try
            {
                if (args[0] == "--setup-zapret")
                    ZapretPackage.InstallAsync(CancellationToken.None, elevated: true).GetAwaiter().GetResult();
                else if (WarpInstaller.InstallIfMissingAsync(CancellationToken.None, fromSetup: true).GetAwaiter().GetResult())
                    Environment.ExitCode = 3010;
            }
            catch (Exception error)
            {
                Debug.WriteLine(error);
                Environment.ExitCode = 1;
            }
            return;
        }

        if (args.Length != 0 && args[0] is "--zapret-admin" or "--install-zapret")
        {
            try
            {
                if (args is ["--install-zapret", var archive])
                {
                    ZapretPackage.InstallElevated(archive);
                    return;
                }

                if (args[0] != "--zapret-admin" || args.Length is not (3 or 4) ||
                    !Enum.TryParse<ZapretAction>(args[1], out var action) ||
                    !Enum.IsDefined(action))
                    throw new ArgumentException("Неизвестная команда Zapret.");

                new ZapretInstallation(args[2]).RunElevatedAsync(action, args.ElementAtOrDefault(3))
                    .GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                MessageBox.Show(error.Message, "Zapret", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return;
        }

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
    private readonly MainWindow results;
    private UserSettings settings;
    private CancellationTokenSource? operation;
    private bool updateChecked;
    private string? adapterName;
    private string dnsStatus = "";
    private string? warpStatus;
    private CancellationTokenSource? statusRefresh;
    private NetworkBinding? reportNetwork;
    private bool writing;

    private string? AdapterIssue => adapterName is not null ? null : settings.AdapterId is null
        ? "Сетевой адаптер не настроен. Выберите адаптер в настройках и нажмите «Сохранить»."
        : "Сохранённый сетевой адаптер недоступен. Выберите доступный адаптер и нажмите «Сохранить».";

    public TrayApplication(UserSettings settings)
    {
        this.settings = settings;
        results = new(settings, SavePreferences, withWarp => RunAsync(Operation.Check, withWarp),
            candidate => RunAsync(Operation.ConnectSelected, selected: candidate), OpenDirectory, () => operation?.Cancel(),
            SaveZapretDirectory, InstallZapretAsync, InstallWarpAsync, RunZapretAsync)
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
                results.SelectSettings();
                ShowResults();
            };
            firstRun.Start();
        }
    }

    private async Task RunAsync(Operation action, bool checkWithWarp = false, ResolverResult? selected = null)
    {
        if (operation is not null)
            return;

        if (action != Operation.Disable)
        {
            RefreshState();
            if (AdapterIssue is { } issue)
            {
                results.SelectSettings();
                ShowResults();
                MessageBox.Show(results, issue, "DnsSwitcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        using var lifetime = new CancellationTokenSource();
        operation = lifetime;
        writing = action is Operation.Disable or Operation.ConnectSelected;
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
            if (action == Operation.ConnectSelected && selected is not null)
            {
                if (reportNetwork is not { } checkedNetwork || checkedNetwork.AdapterId != id || !checkedNetwork.IsCurrent())
                    throw new InvalidOperationException("Подключение изменилось. Повторите замер.");
                if (!resolvers.Any(resolver => resolver.Enabled && resolver.Address.Equals(selected.Resolver.Address) &&
                        resolver.Template == selected.Resolver.Template))
                    throw new InvalidOperationException("Запись DNS изменилась. Повторите замер.");

                if (settings.AutoConnectWarp)
                    await RunWithWarpAsync(checkedNetwork, [], keepWinner: true, lifetime.Token, selected);
                else
                    await ApplyResolverAsync(checkedNetwork, selected);
                return;
            }

            if (resolvers.All(resolver => !resolver.Enabled))
            {
                const string message = "Все DNS-серверы выключены. Включите хотя бы один в настройках.";
                reportNetwork = null;
                results.LoadReport(adapterName ?? id.ToString(), resolvers.Select(ResolverResult.Skipped).ToArray());
                results.SetNote(message);
                if (action == Operation.Enable)
                    Notify(message, ToolTipIcon.Warning);
                return;
            }

            var domains = Configuration.ReadDomains(LocalFiles.ReadText(LocalFiles.SitesPath));
            var useWarp = action == Operation.Check ? checkWithWarp : settings.AutoConnectWarp;
            if (action == Operation.Check && !useWarp)
            {
                results.SetNote("Проверяем, что Cloudflare WARP отключён…");
                await new WarpClient().DisconnectIfInstalledAsync(lifetime.Token);
            }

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
                    .RunAsync(resolvers, domains, disconnected.Token, dnsOnly: useWarp);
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
            reportNetwork = network;
            results.LoadReport(adapterName ?? id.ToString(), report, dnsOnly: useWarp);
            if (winner is null)
            {
                if (action == Operation.Enable)
                    Notify("Подходящих DNS нет. Результаты доступны в главном окне.", ToolTipIcon.Warning);
                return;
            }

            if (useWarp)
            {
                await RunWithWarpAsync(network, report, keepWinner: action == Operation.Enable, lifetime.Token);
                return;
            }

            if (action == Operation.Check)
                return;

            await ApplyResolverAsync(network, winner);
        }
        catch (OperationCanceledException)
        {
            results.SetNote("Замер отменён.");
            Notify("Замер отменён.");
        }
        catch (Exception error)
        {
            results.SetNote(error.Message);
            if (action is Operation.Enable or Operation.ConnectSelected)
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

    private async Task ApplyResolverAsync(NetworkBinding network, ResolverResult resolver)
    {
        var address = resolver.Resolver.Address.ToString();
        await ApplyAsync("apply", [network.AdapterId.ToString(), address,
            resolver.Template?.AbsoluteUri ?? "null", network.Fingerprint]);
        var message = $"Назначен DNS {address}.";
        results.SetNote(message);
        Notify(message);
    }

    private void SaveZapretDirectory(string directory)
    {
        var updated = settings with { ZapretDirectory = directory };
        LocalFiles.SaveSettings(updated);
        settings = updated;
    }

    private Task<ZapretInstallation> InstallZapretAsync() => RunExclusiveAsync(async cancellation =>
    {
        var installation = await ZapretPackage.InstallAsync(cancellation);
        SaveZapretDirectory(installation.DirectoryPath);
        return installation;
    });

    private Task<bool> InstallWarpAsync() => RunExclusiveAsync(async cancellation =>
    {
        if (await WarpInstaller.InstallIfMissingAsync(cancellation))
            throw new InvalidOperationException("WARP установлен. Перезагрузите Windows для завершения установки.");

        return await new WarpClient().IsInstalledAsync(cancellation);
    });

    private Task<ZapretReport?> RunZapretAsync(ZapretInstallation installation, ZapretAction action, string? strategy) =>
        RunExclusiveAsync(async cancellation =>
        {
            if (action == ZapretAction.Test)
                await DisableAsync(cancellation, announce: false);

            return await installation.RunAsync(action, strategy);
        });

    private async Task<T> RunExclusiveAsync<T>(Func<CancellationToken, Task<T>> run)
    {
        if (operation is not null)
            throw new InvalidOperationException("Дождитесь завершения текущей операции.");

        using var lifetime = new CancellationTokenSource();
        operation = lifetime;
        writing = true;
        try
        {
            UpdateControls();
            return await run(lifetime.Token);
        }
        finally
        {
            writing = false;
            operation = null;
            RefreshState();
            UpdateControls();
        }
    }

    private async Task DisableAsync(CancellationToken cancellation, bool announce = true)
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

        if (!announce)
            return;

        var message = summaries.Count == 0 ? "Активных настроек DnsSwitcher или WARP нет."
            : string.Join(" ", summaries);
        results.SetNote(message);
        Notify(message);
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

    private async Task RunWithWarpAsync(NetworkBinding network, ResolverResult[] report, bool keepWinner,
        CancellationToken cancellation, ResolverResult? selected = null)
    {
        var warp = new WarpClient();
        await warp.VerifyModeAsync(cancellation);
        await DisconnectWarpAsync(warp, cancellation);
        await using var trial = await DnsTrialSession.StartAsync(network, cancellation);

        async Task AssignAndConnectAsync(ResolverResult candidate, CancellationToken token)
        {
            results.SetNote($"Назначаем DNS {candidate.Resolver.Address}…");
            await trial.ApplyAsync(candidate);
            token.ThrowIfCancellationRequested();
            await ConnectWarpAsync(warp, "Ожидаем подключения Cloudflare WARP", token);
        }

        ResolverResult? winner = selected;
        var passed = 0;
        try
        {
            if (selected is not null)
                await AssignAndConnectAsync(selected, cancellation);
            else
            {
                var probe = new NetworkProbe();
                (winner, passed) = await CandidateSelection.CheckWithWarpAsync(report, keepWinner, async (candidate, token) =>
                {
                    await AssignAndConnectAsync(candidate, token);
                    return await CheckWarpCandidateAsync(warp, probe, candidate, token);
                }, token => DisconnectWarpAsync(warp, token), cancellation);
            }
            cancellation.ThrowIfCancellationRequested();

            if (winner is not null)
                await trial.KeepAsync();
        }
        catch (Exception error)
        {
            var cleanupErrors = new List<string>();
            try { await DisconnectWarpAsync(warp, CancellationToken.None); }
            catch (Exception cleanupError) { cleanupErrors.Add($"Отключение WARP не подтверждено. {cleanupError.Message}"); }
            try { await trial.RevertAsync(); }
            catch (Exception cleanupError) { cleanupErrors.Add($"Восстановление DNS не подтверждено. {cleanupError.Message}"); }
            if (cleanupErrors.Count != 0)
                throw new InvalidOperationException($"{error.Message} {string.Join(" ", cleanupErrors)}", error);

            throw;
        }

        if (winner is null)
        {
            await trial.RevertAsync();
            var message = keepWinner
                ? "С WARP ни один DNS не прошёл проверку всех доменов. Предыдущие настройки DNS восстановлены."
                : $"Проверка с WARP завершена. Подходящих DNS: {passed}. Предыдущие настройки DNS восстановлены.";
            results.SetNote(message);
            if (keepWinner)
                Notify(message);
            return;
        }

        var success = selected is null
            ? $"Назначен DNS {winner.Resolver.Address}. Все домены прошли проверку с WARP."
            : $"Назначен DNS {winner.Resolver.Address}. WARP подключён.";
        results.SetNote(success);
        Notify(success);
    }

    private async Task DisconnectWarpAsync(WarpClient warp, CancellationToken cancellation)
    {
        results.SetNote("Ожидаем отключения Cloudflare WARP…");
        if (!await warp.DisconnectIfInstalledAsync(cancellation))
            throw new InvalidOperationException("Команда warp-cli не найдена.");
    }

    private async Task ApplyAsync(string command, string[] arguments)
    {
        writing = true;
        UpdateControls();
        await DnsTrialSession.ApplyAsync([command, ..arguments]);
    }

    private void SavePreferences(Guid adapter, bool autoRun, bool autoConnectWarp)
    {
        if (adapter != settings.AdapterId && SwitchJournal.Read().Applied is { } prior &&
            NetworkBinding.List().Any(item => item.Id == prior.Adapter) &&
            WindowsDns.Read(prior.Adapter).Matches(prior.State))
            throw new InvalidOperationException("Сначала нажмите «Отключить» для прежнего адаптера.");

        var previous = StartupRegistration.IsEnabled();
        StartupRegistration.SetEnabled(autoRun);
        try
        {
            var updated = settings with { AdapterId = adapter, AutoConnectWarp = autoConnectWarp };
            LocalFiles.SaveSettings(updated);
            settings = updated;
        }
        catch
        {
            StartupRegistration.SetEnabled(previous);
            throw;
        }

        RefreshState();
        UpdateControls();
    }

    private void RefreshState()
    {
        adapterName = NetworkBinding.List().FirstOrDefault(item => item.Id == settings.AdapterId)?.Name;
        adapter.Text = adapterName is not null ? $"Адаптер: {adapterName}"
            : settings.AdapterId is null ? "Сетевой адаптер не настроен" : "Сетевой адаптер недоступен";
        results.SetAdapterIssue(AdapterIssue);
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
        var idle = operation is null;
        enable.Enabled = disable.Enabled = exit.Enabled = idle;
        results.UpdateActions(idle, operation is not null && !writing);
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
        if (!updateChecked && operation is null)
        {
            updateChecked = true;
            _ = CheckForUpdateAsync();
        }
    }

    private async Task CheckForUpdateAsync()
    {
        var updates = new ReleaseUpdates();
        ReleaseUpdate? release;
        try { release = await updates.CheckAsync(UpdateEdition.WindowsDesktop); }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return;
        }

        if (release is null || results.IsDisposed)
            return;
        if (!results.Visible || operation is not null)
        {
            updateChecked = false;
            return;
        }
        var consent = MessageBox.Show(results,
            $"Доступна версия DnsSwitcher {release.Version.ToString(3)}. Установить обновление с GitHub?",
            "Обновление DnsSwitcher", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (consent != DialogResult.OK)
            return;

        try
        {
            results.SetNote("Скачиваем и проверяем обновление DnsSwitcher…");
            await RunExclusiveAsync(async cancellation =>
            {
                await updates.StartWindowsSetupAsync(release, cancellation);
                return true;
            });
            ExitThread();
        }
        catch (Exception error)
        {
            results.SetNote($"Не удалось обновить DnsSwitcher. {error.Message}");
        }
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

    private enum Operation { Check, Enable, ConnectSelected, Disable }
}
