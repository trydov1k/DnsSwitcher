using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.LinuxDesktop;

internal sealed class MainWindow : Window
{
    private readonly string configDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "dnsswitcher");
    private readonly List<Button> actions = [];
    private readonly ComboBox interfaces = new() { MinWidth = 210, PlaceholderText = "Сетевой интерфейс" };
    private readonly CheckBox warp = new() { Content = "Проверить с WARP", IsChecked = true };
    private readonly CheckBox autoWarp = new() { Content = "Автоматически подключать WARP", IsChecked = true };
    private readonly ListBox results = new() { MinHeight = 120 };
    private readonly TextBox details = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap };
    private string? measuredInterface;
    private DesktopPreferences preferences = new(null, true);
    private bool busy;
    private string PreferencesPath => Path.Combine(configDirectory, "desktop.json");

    public MainWindow()
    {
        Title = "DnsSwitcher";
        Width = 840;
        Height = 620;
        MinWidth = 620;
        MinHeight = 460;
        Content = Tabs(
            ("Проверка DNS", MakeDnsTab()),
            ("Настройки", MakeSettingsTab()),
            ("WARP", MakeComponentTab("warp", "Подключить WARP", "Отключить WARP",
                "Установите и зарегистрируйте клиент Cloudflare. Для смены DNS нужен режим Traffic only.",
                "https://developers.cloudflare.com/warp-client/get-started/linux/", elevated: false)),
            ("Zapret", MakeComponentTab("zapret", "Включить Zapret", "Выключить Zapret",
                "Установите и настройте нативную службу Zapret для Linux от bol-van.",
                "https://github.com/bol-van/zapret2", elevated: true)));
        Closing += (_, args) => args.Cancel = busy;
        Opened += async (_, _) =>
        {
            await RunAsync(notice, InitializeAsync);
            await CheckForUpdateAsync();
        };
    }

    private async Task CheckForUpdateAsync()
    {
        ReleaseUpdate? release;
        try { release = await new ReleaseUpdates().CheckAsync(UpdateEdition.LinuxDesktop); }
        catch (Exception error)
        {
            Debug.WriteLine(error);
            return;
        }
        if (release is null || !IsVisible || busy)
            return;

        var version = release.Version.ToString(3);
        var dialog = new Window
        {
            Title = "Обновление DnsSwitcher", Width = 430, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var confirm = new Button { Content = "Обновить" };
        var cancel = new Button { Content = "Отмена", IsCancel = true };
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        var content = Stack(new TextBlock
        {
            Text = $"Доступна версия DnsSwitcher {version}. Установить обновление с GitHub?",
            TextWrapping = TextWrapping.Wrap
        }, Row(confirm, cancel));
        content.Margin = new Thickness(20);
        dialog.Content = content;
        if (!await dialog.ShowDialog<bool>(this))
            return;

        var installed = false;
        await RunAsync(notice, async () =>
        {
            notice.Text = "Скачиваем и устанавливаем обновление DnsSwitcher…";
            var result = await RunCliAsync(true, "update", "--install-desktop", version);
            if (result.Code != 0)
                throw new InvalidOperationException(result.Text);
            notice.Text = result.Text;
            installed = true;
        });
        if (!installed)
            return;
        try
        {
            var executable = Path.Combine(AppContext.BaseDirectory, "dnsswitcher-desktop");
            Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false })?.Dispose();
            Close();
        }
        catch (Exception error) { notice.Text = $"Обновление установлено. Откройте DnsSwitcher заново. {error.Message}"; }
    }

    private Control MakeDnsTab()
    {
        var toolbar = Row(
            Action("Проверить DNS", notice, () => MeasureAsync("test")),
            Action("Подключить", notice, () => MeasureAsync("connect")),
            Action("Подключить выбранный", notice, ConnectSelectedAsync),
            Action("Отключить", notice, DisconnectAsync),
            Action("Статус", notice, () => DisplayAsync(notice, false, "status", "--interface", RequireInterface())));
        var panel = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,*"), RowSpacing = 10, Margin = new Thickness(0, 12) };
        Control[] controls = [toolbar, warp, notice, results, details];
        for (var index = 0; index < controls.Length; index++)
        {
            Grid.SetRow(controls[index], index);
            panel.Children.Add(controls[index]);
        }
        return panel;
    }

    private Control MakeSettingsTab()
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var general = Stack(new TextBlock { Text = "Сетевой интерфейс" },
            Row(interfaces, Action("Обновить список", status, async () =>
                {
                    await LoadInterfacesAsync();
                    status.Text = "Список обновлён.";
                }),
                Action("Сохранить", status, () =>
                {
                    if (interfaces.SelectedItem is not string selected)
                        throw new InvalidOperationException("Выберите сетевой интерфейс.");
                    var updated = new DesktopPreferences(selected, autoWarp.IsChecked == true);
                    LocalFiles.Save(PreferencesPath, JsonSerializer.Serialize(updated));
                    preferences = updated;
                    notice.Text = status.Text = $"Сохранён интерфейс {selected}.";
                    return Task.CompletedTask;
                })), autoWarp, status);
        interfaces.SelectionChanged += (_, _) =>
        {
            if (interfaces.SelectedItem is string name && name != preferences.Interface)
                status.Text = "Нажмите «Сохранить», чтобы применить выбор.";
        };
        return Tabs(("Основные", general), ("DNS-серверы", MakeEditor("dns.config", true)),
            ("Проверяемые сайты", MakeEditor("servicesToUnblock.config", false)));
    }

    private Control MakeEditor(string fileName, bool resolvers)
    {
        var path = Path.Combine(configDirectory, fileName);
        var editor = new TextBox { AcceptsReturn = true, MinHeight = 180, MaxHeight = 340 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var buttons = Row(
            Action("Загрузить", status, () =>
            {
                editor.Text = LocalFiles.ReadText(path);
                status.Text = "Файл загружен.";
                return Task.CompletedTask;
            }),
            Action("Сохранить", status, () =>
            {
                var content = editor.Text ?? "";
                if (resolvers)
                    Configuration.ReadResolvers(content);
                else
                    Configuration.ReadDomains(content);
                LocalFiles.Save(path, content);
                measuredInterface = null;
                status.Text = "Файл сохранён.";
                return Task.CompletedTask;
            }));
        return Stack(buttons, editor, status);
    }

    private Control MakeComponentTab(string component, string start, string stop, string setup, string url, bool elevated)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var buttons = new List<Control>
        {
            Action("Статус", status, () => DisplayAsync(status, false, component, "status")),
            Action(start, status, () => DisplayAsync(status, elevated, component, "start")),
            Action(stop, status, () => DisplayAsync(status, elevated, component, "stop"))
        };
        if (component == "warp")
        {
            buttons.Add(Action("Проверить режим", status, () => DisplayAsync(status, false, "warp", "verify")));
            buttons.Add(Action("Включить Traffic only", status, () => DisplayAsync(status, false, "warp", "traffic-only")));
        }
        else
        {
            buttons.Add(Action("Диагностика", status, () =>
            {
                var start = new ProcessStartInfo("/usr/bin/x-terminal-emulator") { UseShellExecute = false };
                foreach (var argument in new[] { "-e", "/usr/bin/pkexec", "/opt/dnsswitcher/dnsswitcher", "zapret", "test" })
                    start.ArgumentList.Add(argument);
                Process.Start(start)?.Dispose();
                status.Text = "Следуйте инструкциям Zapret в терминале.";
                return Task.CompletedTask;
            }));
        }
        return Stack(new TextBlock { Text = setup, TextWrapping = TextWrapping.Wrap },
            Row([.. buttons]), Action("Инструкция по установке", status, () =>
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
                status.Text = "";
                return Task.CompletedTask;
            }), status);
    }

    private async Task InitializeAsync()
    {
        Directory.CreateDirectory(configDirectory);
        foreach (var name in new[] { "dns.config", "servicesToUnblock.config" })
        {
            var destination = Path.Combine(configDirectory, name);
            if (!File.Exists(destination))
                LocalFiles.Save(destination, LocalFiles.ReadText(Path.Combine(AppContext.BaseDirectory, "defaults", name)));
        }
        if (File.Exists(PreferencesPath))
            preferences = JsonSerializer.Deserialize<DesktopPreferences>(LocalFiles.ReadText(PreferencesPath)) ?? preferences;
        autoWarp.IsChecked = preferences.AutoConnectWarp;
        await LoadInterfacesAsync();
        notice.Text = interfaces.SelectedItem is not null ? $"Выбран интерфейс {preferences.Interface}."
            : "Выберите и сохраните интерфейс на вкладке «Настройки».";
    }

    private async Task LoadInterfacesAsync()
    {
        var output = await RunCliAsync(false, "interfaces");
        if (output.Code != 0)
            throw new InvalidOperationException(output.Text);
        var names = Lines(output.Text).Select(line => line.Split('\t')[0]).ToArray();
        interfaces.ItemsSource = names;
        interfaces.SelectedItem = names.FirstOrDefault(name => name == preferences.Interface);
    }

    private string RequireInterface()
    {
        return preferences.Interface ??
            throw new InvalidOperationException("Выберите и сохраните интерфейс на вкладке «Настройки».");
    }

    private async Task MeasureAsync(string command)
    {
        var name = RequireInterface();
        measuredInterface = null;
        results.ItemsSource = null;
        details.Text = "";
        var useWarp = command == "test" ? warp.IsChecked == true : preferences.AutoConnectWarp;
        if (command == "test" && !useWarp)
        {
            var stopped = await RunCliAsync(false, "warp", "stop");
            if (stopped.Code != 0)
                throw new InvalidOperationException(stopped.Text);
        }
        string[] arguments = [command, "--interface", name, "--config-dir", configDirectory];
        if (useWarp)
            arguments = [..arguments, "--warp"];
        var output = await RunCliAsync(command == "connect" || useWarp, arguments);
        details.Text = output.Text;
        var records = Lines(output.Text).Select(line => line.Split('\t')).ToArray();
        var warpResults = records.Where(fields => fields is ["WARP", _, _])
            .ToDictionary(fields => fields[1], fields => fields[2]);
        var candidates = records
            .Where(fields => fields.Length == 5 && fields[4] != "отключён" && Configuration.ParseIPv4(fields[0]) is not null)
            .Select(fields => new Candidate(fields[0], string.Join("   ",
                fields.Take(4).Append(warpResults.GetValueOrDefault(fields[0], fields[4]))))).ToArray();
        results.ItemsSource = candidates;
        measuredInterface = candidates.Length == 0 ? null : name;
        notice.Text = output.Code == 0 ? "Операция завершена." : "Подробнее о результате — в отчёте.";
    }

    private Task ConnectSelectedAsync()
    {
        var name = RequireInterface();
        if (measuredInterface != name || results.SelectedItem is not Candidate candidate)
            throw new InvalidOperationException("Проверьте DNS и выберите сервер из результатов для текущего интерфейса.");
        string[] arguments = ["connect", "--interface", name, "--config-dir", configDirectory, "--dns", candidate.Address];
        if (preferences.AutoConnectWarp)
            arguments = [..arguments, "--warp"];

        return DisplayAsync(notice, true, arguments);
    }

    private async Task DisconnectAsync()
    {
        var name = RequireInterface();
        var tunnel = await RunCliAsync(false, "warp", "stop");
        var dns = await RunCliAsync(true, "disconnect", "--interface", name);
        notice.Text = dns.Text + Environment.NewLine + tunnel.Text;
    }

    private async Task DisplayAsync(TextBlock target, bool elevated, params string[] arguments) =>
        target.Text = (await RunCliAsync(elevated, arguments)).Text;

    private Button Action(string caption, TextBlock target, Func<Task> command)
    {
        var button = new Button { Content = caption };
        button.Click += async (_, _) => await RunAsync(target, command);
        actions.Add(button);
        return button;
    }

    private async Task RunAsync(TextBlock target, Func<Task> command)
    {
        if (busy)
            return;
        busy = true;
        foreach (var action in actions)
            action.IsEnabled = false;
        target.Text = "Выполняется…";
        try { await command(); }
        catch (Exception error) { target.Text = error.Message; }
        finally
        {
            busy = false;
            foreach (var action in actions)
                action.IsEnabled = true;
        }
    }

    private static async Task<(int Code, string Text)> RunCliAsync(bool elevated, params string[] arguments)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "dnsswitcher");
        if (elevated && executable != "/opt/dnsswitcher/dnsswitcher")
            throw new InvalidOperationException("Для изменения DNS и управления Zapret установите пакет DnsSwitcher Desktop.");
        var start = new ProcessStartInfo(elevated ? "/usr/bin/pkexec" : executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (elevated)
            start.ArgumentList.Add(executable);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить DnsSwitcher CLI.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var text = string.Join(Environment.NewLine, new[] { (await output).Trim(), (await errors).Trim() }
            .Where(value => value.Length != 0));
        return (process.ExitCode, text.Length == 0 ? $"Код завершения: {process.ExitCode}." : text);
    }

    private static string[] Lines(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private static TabControl Tabs(params (string Header, Control Content)[] tabs) => new()
    {
        Margin = new Thickness(12),
        ItemsSource = tabs.Select(tab => new TabItem { Header = tab.Header, Content = tab.Content }).ToArray()
    };

    private static WrapPanel Row(params Control[] controls)
    {
        var panel = new WrapPanel();
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 8, 6);
            panel.Children.Add(control);
        }
        return panel;
    }

    private static StackPanel Stack(params Control[] controls)
    {
        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 12, Margin = new Thickness(0, 12) };
        foreach (var control in controls)
            panel.Children.Add(control);
        return panel;
    }

    private sealed record Candidate(string Address, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed record DesktopPreferences(string? Interface, bool AutoConnectWarp);
}
