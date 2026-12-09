using System.Diagnostics;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal sealed class WarpSetupPage : TabPage
{
    private readonly WarpClient warp = new();
    private readonly Func<Task<bool>> installWarp;
    private readonly Label status = new() { AutoSize = true, MaximumSize = new(520, 0) };
    private readonly Button install = new() { AutoSize = true, Text = "Установить WARP", Enabled = false };
    private readonly Button check = new() { AutoSize = true, Text = "Проверить WARP" };
    private bool busy;

    public WarpSetupPage(Func<Task<bool>> installWarp) : base("WARP")
    {
        this.installWarp = installWarp;
        var terms = new LinkLabel { AutoSize = true, Text = "Условия Cloudflare WARP" };
        terms.LinkClicked += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://www.cloudflare.com/application/terms/")
                    { UseShellExecute = true })?.Dispose();
            }
            catch (Exception error) { status.Text = error.Message; }
        };
        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new(16)
        };
        layout.Controls.AddRange([status, terms, install, check]);
        Controls.Add(layout);

        VisibleChanged += async (_, _) =>
        {
            if (Visible)
                await CheckAsync();
        };
        install.Click += async (_, _) => await CheckAsync(installFirst: true);
        check.Click += async (_, _) => await CheckAsync();
    }

    private async Task CheckAsync(bool installFirst = false)
    {
        if (busy)
            return;

        busy = true;
        install.Enabled = check.Enabled = false;
        status.Text = installFirst
            ? "Скачиваем WARP с сайта Cloudflare. Завершите установку в открывшемся окне."
            : "Проверяем Cloudflare WARP…";
        try
        {
            var installed = installFirst ? await installWarp() : await warp.IsInstalledAsync(CancellationToken.None);
            if (installed)
            {
                await warp.VerifyModeAsync(CancellationToken.None);
                status.Text = "WARP установлен. Режим Traffic only включён.";
            }
            else
            {
                status.Text = "WARP не найден. Установщик Cloudflare откроется после скачивания.";
                install.Enabled = true;
            }
        }
        catch (Exception error)
        {
            status.Text = error.Message;
        }
        finally
        {
            check.Enabled = true;
            busy = false;
        }
    }
}
