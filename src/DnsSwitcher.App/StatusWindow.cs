using DnsSwitcher.Core;

namespace DnsSwitcher.App;

internal sealed class StatusWindow : Form
{
    private readonly Label note = new() { AutoSize = true, Padding = new(8), Dock = DockStyle.Top };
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

    public StatusWindow()
    {
        Text = "DnsSwitcher — результаты";
        MinimumSize = new(590, 400);
        Size = new(820, 520);
        StartPosition = FormStartPosition.CenterScreen;
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        grid.Columns.Add("server", "DNS-сервер");
        grid.Columns.Add("group", "Группа");
        grid.Columns.Add("protocol", "Протокол");
        grid.Columns.Add("success", "Успешные запросы");
        grid.Columns.Add("median", "Медиана, мс");
        grid.Columns.Add("role", "Результат");
        foreach (DataGridViewColumn column in grid.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
        grid.SelectionChanged += (_, _) => ShowDetails();
        split.Panel1.Controls.Add(grid);
        split.Panel2.Controls.Add(details);
        Controls.Add(split);
        Controls.Add(note);
        Shown += (_, _) => split.SplitterDistance = split.Height / 2;
        FormClosing += (_, args) =>
        {
            if (args.CloseReason == CloseReason.UserClosing)
            {
                args.Cancel = true;
                Hide();
            }
        };
        SetNote("Запустите проверку DNS из меню в трее.");
    }

    public void SetNote(string text) => note.Text = text;

    public void LoadReport(string adapter, ResolverResult[] report)
    {
        grid.Rows.Clear();
        var winner = report.FirstOrDefault(result => result.Eligible);
        foreach (var result in report)
        {
            var index = grid.Rows.Add(result.Resolver.Address.ToString(), result.Resolver.Group,
                result.Template is null ? "DNS" : "DoH", $"{result.Successful}/{result.Attempts}",
                double.IsFinite(result.Median) ? result.Median.ToString("0.0") : "—",
                result == winner ? "Победитель" : result.Eligible ? "Подходит" : "Не подходит");
            grid.Rows[index].Tag = result;
        }
        SetNote(winner is null ? $"{adapter} · подходящих DNS нет" : $"{adapter} · лучший DNS: {winner.Resolver.Address}");
        ShowDetails();
    }

    private void ShowDetails()
    {
        if (grid.CurrentRow?.Tag is not ResolverResult result)
        {
            details.Clear();
            return;
        }

        details.Lines = result.Sites.SelectMany(site => new[] { $"{site.Domain} — {site.Error ?? "HTTPS доступен"}" }
            .Concat(site.Attempts.Where(attempt => attempt.Error is not null).Select(attempt => $"  {attempt.Error}")))
            .ToArray();
    }
}
