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
        if (operation is not null || settings.AdapterId is not { } id)
            return;

        using var lifetime = new CancellationTokenSource();
        operation = lifetime;
        try
        {
            UpdateMenu();
            if (action == Operation.Disable)
            {
                await ApplyAsync("reset", [id.ToString()]);
                Notify("IPv4 DNS переведён в автоматический режим.");
                return;
            }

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
                    .RunAsync(resolvers, domains, settings.UseDoh, disconnected.Token);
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
            results.LoadReport(adapterName ?? id.ToString(), report);
            if (action == Operation.Check || winner is null)
            {
                ShowResults();
                return;
            }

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

    private async Task ApplyAsync(string command, string[] arguments)
    {
        writing = true;
        UpdateMenu();
        var launch = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "DnsSwitcher.Admin.exe"))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        };
        launch.ArgumentList.Add(command);
        foreach (var argument in arguments)
            launch.ArgumentList.Add(argument);

        try
        {
            using var child = Process.Start(launch) ?? throw new InvalidOperationException("Команда DNS не запущена.");
            await child.WaitForExitAsync();
            if (child.ExitCode != 0)
            {
                var message = child.ExitCode switch
                {
                    3 => "Windows не применила запрошенный режим DNS. Предыдущие настройки восстановлены.",
                    4 => "Подключение изменилось. Повторите замер.",
                    5 => "Для настройки DNS требуются права администратора.",
                    6 => "Другая операция DNS ещё выполняется.",
                    7 => "Не удалось подтвердить восстановление настроек DNS. Повторите операцию с повышением прав.",
                    8 => "Сначала выключите DNS, назначенный приложением на прежнем адаптере.",
                    _ => "Не удалось изменить настройки DNS."
                };
                throw new InvalidOperationException(message);
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Запрос на повышение прав отклонён.", error);
        }
    }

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

    private void SavePreferences(Guid adapter, bool useDoh, bool autoRun)
    {
        if (adapter != settings.AdapterId && SwitchJournal.Read().Applied is { } prior &&
            NetworkBinding.List().Any(item => item.Id == prior.Adapter) &&
            WindowsDns.Read(prior.Adapter).Matches(prior.State))
            throw new InvalidOperationException("Сначала нажмите «Выкл» для прежнего адаптера.");

        var previous = StartupRegistration.IsEnabled();
        StartupRegistration.SetEnabled(autoRun);
        try
        {
            var updated = settings with { AdapterId = adapter, UseDoh = useDoh };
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
            var pending = SwitchJournal.Read().Pending;
            status.Text = $"{adapterName}: {actual.Describe()}" +
                (pending is null ? "" : " · незавершённое переключение");
        }
        catch (Exception error)
        {
            status.Text = $"{adapterName}: {error.Message}";
        }
    }

    private void UpdateMenu()
    {
        var idle = operation is null;
        check.Enabled = enable.Enabled = disable.Enabled = idle && adapterName is not null;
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
