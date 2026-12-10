using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal sealed class ZapretPage : TabPage
{
    private readonly Func<ZapretInstallation, ZapretAction, string?, Task<ZapretReport?>> run;
    private readonly Action<string> saveDirectory;
    private readonly Func<Task<ZapretInstallation>> installZapret;
    private readonly Button install = new() { Text = $"Установить Zapret {ZapretPackage.Version}", AutoSize = true };
    private readonly Button choose = new() { Text = "Выбрать папку с Zapret", AutoSize = true };
    private readonly Button test = new() { Text = "Тест конфигураций Zapret", AutoSize = true };
    private readonly Button enable = new() { Text = "Включить Zapret", AutoSize = true };
    private readonly Button disable = new() { Text = "Выключить Zapret", AutoSize = true };
    private readonly Label path = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly Label message = new() { Dock = DockStyle.Fill, AutoSize = true };
    private readonly TextBox reportText = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false
    };
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 2000 };
    private string? directory;
    private ZapretReport? report;
    private bool idle = true;
    private string? installedVersion;
    private bool upgradeOffered;

    public ZapretPage(string? directory, Action<string> saveDirectory, Func<Task<ZapretInstallation>> installZapret,
        Func<ZapretInstallation, ZapretAction, string?, Task<ZapretReport?>> run) : base("Zapret")
    {
        this.directory = ZapretPackage.FindInstalled(directory)?.DirectoryPath ?? directory;
        this.saveDirectory = saveDirectory;
        this.installZapret = installZapret;
        this.run = run;

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        actions.Controls.AddRange([choose, install, test, enable, disable]);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new(12)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(path, 0, 0);
        layout.Controls.Add(status, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        layout.Controls.Add(message, 0, 3);
        layout.Controls.Add(reportText, 0, 4);
        Controls.Add(layout);

        choose.Click += (_, _) => ChooseDirectory();
        install.Click += async (_, _) => await InstallAsync();
        test.Click += async (_, _) => await ExecuteAsync(ZapretAction.Test);
        enable.Click += async (_, _) => await ExecuteAsync(ZapretAction.Enable);
        disable.Click += async (_, _) => await ExecuteAsync(ZapretAction.Disable);

        refresh.Tick += (_, _) => RefreshStatus();
        VisibleChanged += async (_, _) =>
        {
            refresh.Enabled = Visible;
            if (!Visible)
                return;

            if (idle)
                LoadReport();
            else
                RefreshStatus();

            if (idle && !upgradeOffered && installedVersion == ZapretPackage.LegacyVersion)
            {
                upgradeOffered = true;
                var choice = MessageBox.Show(this,
                    $"Найден Zapret {installedVersion}. Перейти на Zapret {ZapretPackage.Version}?",
                    "Обновление Zapret", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (choice == DialogResult.Yes)
                    await InstallAsync();
            }
        };
        UpdateButtons();
    }

    public void SetIdle(bool value)
    {
        idle = value;
        UpdateButtons();
        if (Visible)
            RefreshStatus();
    }

    private void ChooseDirectory()
    {
        using var dialog = new FolderBrowserDialog { ShowNewFolderButton = false, SelectedPath = directory ?? "" };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            var selected = new ZapretInstallation(dialog.SelectedPath);
            saveDirectory(selected.DirectoryPath);
            directory = selected.DirectoryPath;
            LoadReport();
        }
        catch (Exception error) { message.Text = error.Message; }
    }

    private async Task InstallAsync()
    {
        message.Text = $"Скачиваем Zapret {ZapretPackage.Version} из официального релиза Flowseal…";
        try
        {
            directory = (await installZapret()).DirectoryPath;
            LoadReport();
            message.Text = $"Zapret {ZapretPackage.Version} установлен. Можно запустить тест конфигураций.";
        }
        catch (Exception error) { message.Text = error.Message; }
    }

    private async Task ExecuteAsync(ZapretAction action)
    {
        try
        {
            if (directory is null)
                return;
            var installation = new ZapretInstallation(directory);
            string? strategy = null;
            var enableAfterTest = false;
            if (action == ZapretAction.Enable)
            {
                report = installation.LatestReport();
                ShowReport();
                strategy = report?.Strategy;
                if (strategy is null)
                {
                    message.Text = "В отчёте нет доступной конфигурации. Сначала запустите тесты.";
                    return;
                }

                if (report!.IsStale(DateTimeOffset.UtcNow))
                {
                    var choice = MessageBox.Show(this,
                        "Тестам больше суток. Запустить новые перед включением?\n«Нет» — включить конфигурацию из последнего отчёта.",
                        "Тесты Zapret", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (choice == DialogResult.Cancel)
                        return;
                    if (choice == DialogResult.Yes)
                    {
                        enableAfterTest = true;
                        action = ZapretAction.Test;
                    }
                }
            }

            message.Text = action == ZapretAction.Test
                ? "Отключаем DNS, WARP и активный Zapret, затем тестируем все конфигурации. Это может занять несколько минут."
                : "Выполняется команда Zapret…";
            var fresh = await run(installation, action, action == ZapretAction.Enable ? strategy : null);
            if (fresh is not null)
            {
                report = fresh;
                ShowReport();
            }

            if (enableAfterTest && fresh?.Strategy is { } winner)
            {
                message.Text = $"Включаем лучшую конфигурацию: {winner}";
                await run(installation, ZapretAction.Enable, winner);
                action = ZapretAction.Enable;
            }

            message.Text = action switch
            {
                ZapretAction.Test when report?.Strategy is not null => $"Тесты завершены. Лучшая конфигурация: {report.Strategy}",
                ZapretAction.Test => "Тесты завершены. Zapret не выбрал доступную конфигурацию.",
                ZapretAction.Enable => "Zapret включён.",
                _ => "Zapret выключен."
            };
        }
        catch (Exception error) { message.Text = error.Message; }
        finally { RefreshStatus(); }
    }

    private void LoadReport()
    {
        report = null;
        installedVersion = null;
        message.Text = "";
        try
        {
            if (directory is not null)
            {
                var installation = new ZapretInstallation(directory);
                installedVersion = installation.Version;
                report = installation.LatestReport();
            }
        }
        catch (Exception error) { message.Text = error.Message; }

        path.Text = directory ?? "Папка Zapret не выбрана.";
        UpdateButtons();
        ShowReport();
        RefreshStatus();
    }

    private void ShowReport()
    {
        reportText.Text = report is null ? "" : $"Отчёт Zapret от {report.Time.LocalDateTime:g}\r\n\r\n{report.Text}";
    }

    private void RefreshStatus()
    {
        try
        {
            var state = ZapretInstallation.ReadStatus();
            status.Text = state.Running ? $"Статус Zapret: включён · {state.Strategy ?? "конфигурация неизвестна"}"
                : "Статус Zapret: выключен";
        }
        catch (Exception error) { status.Text = $"Статус Zapret недоступен. {error.Message}"; }
    }

    private void UpdateButtons()
    {
        choose.Enabled = idle;
        install.Visible = installedVersion != ZapretPackage.Version;
        install.Text = installedVersion is null ? $"Установить Zapret {ZapretPackage.Version}"
            : $"Перейти на Zapret {ZapretPackage.Version}";
        install.Enabled = idle;
        test.Enabled = enable.Enabled = disable.Enabled = idle && installedVersion is not null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            refresh.Dispose();
        base.Dispose(disposing);
    }
}
