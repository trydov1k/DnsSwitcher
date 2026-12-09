using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal sealed class MainWindow : Form
{
    private readonly Label note = new() { AutoSize = true, Padding = new(8), Dock = DockStyle.Fill };
    private readonly Label adapterNotice = new()
    {
        AutoSize = true, Padding = new(8), Dock = DockStyle.Fill,
        BackColor = SystemColors.Info, ForeColor = SystemColors.InfoText, Visible = false
    };
    private readonly Button check = new() { Text = "Проверить DNS", AutoSize = true };
    private readonly CheckBox checkWithWarp = new() { Text = "Проверить с WARP", AutoSize = true, Checked = true };
    private readonly TabControl pages = new() { Dock = DockStyle.Fill };
    private readonly SettingsPage settingsPage;
    private readonly ZapretPage zapretPage;
    private readonly Button cancel = new() { Text = "Отменить замер", AutoSize = true, Visible = false };
    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, MultiSelect = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect
    };
    private readonly TextBox details = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical
    };

    private readonly Dictionary<(int Position, string Domain), string?> warpResults = [];
    private bool dnsOnly;

    public MainWindow(UserSettings settings, Action<Guid, bool, bool> savePreferences,
        Func<bool, Task> checkDns, Func<ResolverResult, Task> connectDns, Action openDirectory,
        Action cancelCheck, Action<string> saveZapretDirectory, Func<Task<ZapretInstallation>> installZapret,
        Func<Task<bool>> installWarp,
        Func<ZapretInstallation, ZapretAction, string?, Task<ZapretReport?>> runZapret)
    {
        Text = "DnsSwitcher";
        MinimumSize = new(620, 400);
        Size = new(820, 520);
        StartPosition = FormStartPosition.CenterScreen;
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        grid.Columns.Add("server", "DNS-сервер");
        grid.Columns.Add("group", "Группа");
        grid.Columns.Add("protocol", "Протокол");
        grid.Columns.Add("success", "Успешные запросы");
        grid.Columns.Add("median", "Медиана, мс");
        grid.Columns.Add("role", "Результат");
        var connectColumn = grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "connect", AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells, MinimumWidth = 100
        });
        foreach (DataGridViewColumn column in grid.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
        grid.SelectionChanged += (_, _) => ShowDetails();
        grid.CellContentClick += async (_, args) =>
        {
            if (check.Enabled && args.RowIndex >= 0 && args.ColumnIndex == connectColumn &&
                grid.Rows[args.RowIndex].Tag is ResolverResult result)
                await connectDns(result);
        };
        split.Panel1.Controls.Add(grid);
        split.Panel2.Controls.Add(details);
        check.Click += async (_, _) => await checkDns(checkWithWarp.Checked);
        cancel.Click += (_, _) => cancelCheck();
        var actions = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, Padding = new(8, 6, 8, 2)
        };
        actions.Controls.AddRange([check, checkWithWarp, cancel]);

        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(actions, 0, 0);
        layout.Controls.Add(note, 0, 1);
        layout.Controls.Add(split, 0, 2);
        var resultsPage = new TabPage("Проверка DNS");
        resultsPage.Controls.Add(layout);
        settingsPage = new SettingsPage(settings, savePreferences, openDirectory, installWarp);
        pages.TabPages.Add(resultsPage);
        pages.TabPages.Add(settingsPage);
        zapretPage = new ZapretPage(settings.ZapretDirectory, saveZapretDirectory, installZapret, runZapret);
        pages.TabPages.Add(zapretPage);
        var windowLayout = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Dock = DockStyle.Fill };
        windowLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        windowLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        windowLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        windowLayout.ClientSizeChanged += (_, _) => adapterNotice.MaximumSize = new(
            Math.Max(1, windowLayout.ClientSize.Width - adapterNotice.Margin.Horizontal), 0);
        windowLayout.Controls.Add(adapterNotice, 0, 0);
        windowLayout.Controls.Add(pages, 0, 1);
        Controls.Add(windowLayout);
        // The results page can be hidden on the first launch.
        void SetInitialSplitterDistance(object? sender, EventArgs args)
        {
            if (!split.Visible || split.Height < split.Panel1MinSize + split.Panel2MinSize + split.SplitterWidth)
                return;

            split.SplitterDistance = split.Height / 2;
            split.VisibleChanged -= SetInitialSplitterDistance;
        }
        split.VisibleChanged += SetInitialSplitterDistance;
        FormClosing += (_, args) =>
        {
            if (args.CloseReason == CloseReason.UserClosing)
            {
                args.Cancel = true;
                Hide();
            }
        };
        SetNote("Результаты появятся после проверки DNS.");
    }

    public void SelectSettings()
    {
        pages.SelectedTab = settingsPage;
        settingsPage.SelectGeneral();
    }

    public void SetAdapterIssue(string? message)
    {
        adapterNotice.Text = message ?? "";
        adapterNotice.Visible = message is not null;
    }

    public void UpdateActions(bool idle, bool canCancel)
    {
        check.Enabled = idle;
        checkWithWarp.Enabled = idle;
        UpdateConnectButtons();
        settingsPage.Enabled = idle;
        zapretPage.SetIdle(idle);
        cancel.Visible = canCancel;
    }

    public void SetNote(string text) => note.Text = text;

    public void AppendNote(string text) => note.Text += Environment.NewLine + text;

    public void LoadReport(string adapter, ResolverResult[] report, bool dnsOnly = false)
    {
        this.dnsOnly = dnsOnly;
        warpResults.Clear();
        grid.Rows.Clear();
        var winner = report.FirstOrDefault(result => result.Eligible);
        foreach (var result in report)
        {
            var address = result.Resolver.Address.ToString();
            var group = result.Resolver.Group;
            if (!result.Resolver.Enabled)
            {
                grid.Rows.Add(address, group, "—", "—", "—", "Отключено");
                continue;
            }

            var index = grid.Rows.Add(address, group,
                result.Template is null ? "DNS" : "DoH", $"{result.Successful}/{result.Attempts}",
                double.IsFinite(result.Median) ? result.Median.ToString("0.0") : "—",
                !result.Eligible ? "Не подходит" : dnsOnly ? "DNS отвечает" : result == winner ? "Победитель" : "Подходит");
            grid.Rows[index].Tag = result;
        }
        SetNote(winner is null ? $"{adapter} · подходящих DNS нет"
            : dnsOnly ? $"{adapter} · рейтинг DNS перед проверкой с WARP" : $"{adapter} · лучший DNS: {winner.Resolver.Address}");
        UpdateConnectButtons();
        ShowDetails();
    }

    private void UpdateConnectButtons()
    {
        foreach (DataGridViewRow row in grid.Rows)
        {
            var cell = row.Cells["connect"];
            var canConnect = check.Enabled && row.Tag is ResolverResult;
            if (canConnect && cell is not DataGridViewButtonCell)
                row.Cells[cell.ColumnIndex] = new DataGridViewButtonCell { Value = "Подключить" };
            else if (!canConnect && cell is DataGridViewButtonCell)
                row.Cells[cell.ColumnIndex] = new DataGridViewTextBoxCell();
        }
    }

    public void RecordWarpResult(ResolverResult resolver, string domain, string? error)
    {
        warpResults[(resolver.Position, domain)] = error;
        ShowDetails();
    }

    public void MarkWarpCandidate(ResolverResult resolver, bool passed)
    {
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (row.Tag is ResolverResult candidate && candidate.Position == resolver.Position)
            {
                row.Cells["role"].Value = passed ? "Прошёл с WARP" : "Сбой с WARP";
                break;
            }
        }
    }

    private void ShowDetails()
    {
        if (grid.CurrentRow?.Tag is not ResolverResult result)
        {
            details.Clear();
            return;
        }

        details.Lines = result.Sites.SelectMany(site => new[] { $"{site.Domain} — {Describe(result, site)}" }
            .Concat(site.Attempts.Where(attempt => attempt.Error is not null).Select(attempt => $"  {attempt.Error}")))
            .ToArray();
    }
    private string Describe(ResolverResult resolver, SiteResult site)
    {
        if (warpResults.TryGetValue((resolver.Position, site.Domain), out var result))
            return result ?? "HTTPS доступен с WARP";
        return site.Error ?? (dnsOnly ? "DNS отвечает, WARP ещё не проверен" : "HTTPS доступен");
    }
}
