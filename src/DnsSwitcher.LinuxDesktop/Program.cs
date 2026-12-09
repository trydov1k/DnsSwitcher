using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;

namespace DnsSwitcher.LinuxDesktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--help"])
        {
            Console.WriteLine("DnsSwitcher Desktop for Linux");
            return 0;
        }
        return AppBuilder.Configure<DesktopApplication>().UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }
}

public sealed class DesktopApplication : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            using var asset = AssetLoader.Open(new Uri("avares://dnsswitcher-desktop/Assets/dns-on.ico"));
            var icon = new WindowIcon(asset);
            window.Icon = icon;
            var menu = new NativeMenu();
            var open = new NativeMenuItem("Открыть DnsSwitcher");
            open.Click += (_, _) => { window.WindowState = WindowState.Normal; window.Activate(); };
            var exit = new NativeMenuItem("Выход");
            exit.Click += (_, _) => window.Close();
            menu.Items.Add(open);
            menu.Items.Add(exit);
            var tray = new TrayIcon { Icon = icon, ToolTipText = "DnsSwitcher", Menu = menu };
            TrayIcon.SetIcons(this, [tray]);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
