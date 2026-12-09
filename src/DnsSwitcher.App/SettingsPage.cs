using System.Text;
using DnsSwitcher.Core;
using DnsSwitcher.Infrastructure;

namespace DnsSwitcher.App;

internal sealed class SettingsPage : TabPage
{
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };

    public SettingsPage(UserSettings settings, Action<Guid, bool, bool> savePreferences, Action openDirectory,
        Func<Task<bool>> installWarp)
        : base("Настройки")
    {
        tabs.TabPages.Add(General(settings, savePreferences, openDirectory));
        tabs.TabPages.Add(new ListEditor(true));
        tabs.TabPages.Add(new ListEditor(false));
        tabs.TabPages.Add(new WarpSetupPage(installWarp));
        Controls.Add(tabs);
    }

    public void SelectGeneral() => tabs.SelectedIndex = 0;

    private static TabPage General(UserSettings settings, Action<Guid, bool, bool> savePreferences, Action openDirectory)
    {
        var page = new TabPage("Основные");
        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new(16)
        };
        var adapter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 430 };
        var auto = new CheckBox { Text = "Запускать при входе в Windows", AutoSize = true };
        var warp = new CheckBox
        {
            Text = "Автоматически подключать WARP", AutoSize = true, Checked = settings.AutoConnectWarp
        };
        var save = new Button { Text = "Сохранить", AutoSize = true, Margin = new(0, 12, 4, 4) };

        var message = new Label { AutoSize = true, MaximumSize = new(510, 0) };
        var savedAdapterId = settings.AdapterId;

        void LoadAdapters(Guid? selected)
        {
            var available = NetworkBinding.List();
            adapter.Items.Clear();
            adapter.Items.AddRange(available);
            adapter.SelectedItem = available.FirstOrDefault(item => item.Id == selected);
        }

        try
        {
            LoadAdapters(settings.AdapterId);
            auto.Checked = StartupRegistration.IsEnabled();
        }
        catch (Exception error)
        {
            message.Text = error.Message;
        }

        save.Enabled = adapter.SelectedItem is Adapter;
        adapter.SelectedIndexChanged += (_, _) =>
        {
            var selected = adapter.SelectedItem as Adapter;
            save.Enabled = selected is not null;
            message.Text = selected is not null && selected.Id != savedAdapterId
                ? "Выбор адаптера ещё не сохранён. Нажмите «Сохранить»."
                : "";
        };
        adapter.DropDown += (_, _) =>
        {
            try { LoadAdapters((adapter.SelectedItem as Adapter)?.Id); }
            catch (Exception error) { message.Text = error.Message; }
        };
        save.Click += (_, _) =>
        {
            if (adapter.SelectedItem is not Adapter item)
                return;

            try
            {
                savePreferences(item.Id, auto.Checked, warp.Checked);
                savedAdapterId = item.Id;
                message.Text = "Настройки сохранены.";
            }
            catch (Exception error)
            {
                message.Text = error.Message;
            }
        };
        var folder = new Button { Text = "Открыть папку конфигурации", AutoSize = true };
        folder.Click += (_, _) => openDirectory();
        layout.Controls.AddRange([
            new Label { Text = "Сетевой адаптер", AutoSize = true }, adapter, auto, warp, save, message, folder
        ]);
        page.Controls.Add(layout);
        return page;
    }
}

internal sealed class ListEditor : TabPage
{
    private readonly bool resolvers;
    private readonly string path;
    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, RowHeadersVisible = false, MultiSelect = false
    };
    private readonly TextBox raw = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, Visible = false, WordWrap = false
    };
    private readonly Label note = new() { AutoEllipsis = true, Dock = DockStyle.Top, Height = 32, Padding = new(5) };
    private readonly FlowLayoutPanel buttons = new()
    {
        Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new(5)
    };
    private readonly Button add;
    private readonly Button remove;
    private readonly Button? up;
    private readonly Button? down;
    private string? loadedText;
    private string loadedEditorText = "";

    public ListEditor(bool resolvers) : base(resolvers ? "DNS-серверы" : "Проверяемые сайты")
    {
        this.resolvers = resolvers;
        path = resolvers ? LocalFiles.DnsPath : LocalFiles.SitesPath;
        if (resolvers)
        {
            grid.Columns.Add("ip", "IPv4-адрес");
            grid.Columns.Add("template", "HTTPS-адрес DoH");
            grid.Columns.Add("group", "Группа");
            grid.Columns.Add(new DataGridViewCheckBoxColumn
            {
                Name = "enabled", HeaderText = "Проверять", MinimumWidth = 85, FillWeight = 65
            });
            grid.Columns["template"]!.FillWeight = 220;
        }
        else
        {
            grid.Columns.Add("host", "Домен");
        }
        foreach (DataGridViewColumn column in grid.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;

        add = Button("Добавить", () =>
        {
            var index = grid.Rows.Add();
            if (resolvers)
                grid.Rows[index].Cells["enabled"].Value = true;
            grid.CurrentCell = grid.Rows[index].Cells[0];
            grid.BeginEdit(true);
        });
        remove = Button("Удалить", () =>
        {
            if (grid.CurrentRow is { } row)
                grid.Rows.Remove(row);
        });
        if (resolvers)
        {
            up = Button("Вверх", () => MoveRow(-1));
            down = Button("Вниз", () => MoveRow(1));
        }
        Button("Сохранить", Save);
        Button("Отмена", LoadFromFile);
        Button("Обновить", RefreshFromFile);
        Controls.Add(grid);
        Controls.Add(raw);
        Controls.Add(note);
        Controls.Add(buttons);
        LoadFromFile();
    }

    private Button Button(string label, Action action)
    {
        var button = new Button { Text = label, AutoSize = true };
        button.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception error)
            {
                note.Text = error.Message;
            }
        };
        buttons.Controls.Add(button);
        return button;
    }

    private void LoadFromFile()
    {
        try { ShowFile(ReadText(), ""); }
        catch (Exception error) { note.Text = error.Message; }
    }

    private void RefreshFromFile()
    {
        var text = ReadText();
        if (string.Equals(text, loadedText, StringComparison.Ordinal))
        {
            note.Text = "Файл не изменился.";
            return;
        }

        if (HasUnsavedChanges() && MessageBox.Show(this,
                "Загрузить файл с диска и сбросить несохранённые изменения?",
                "Обновление списка", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        ShowFile(text, "Список обновлён из файла.");
    }

    private bool HasUnsavedChanges()
    {
        grid.EndEdit();
        try
        {
            var editorText = raw.Visible ? raw.Text : FormatGrid();
            return !string.Equals(editorText, loadedEditorText, StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return true;
        }
    }

    private void ShowFile(string text, string message)
    {
        loadedText = text;
        try
        {
            LoadGrid(text);
            SwitchEditor(false);
            loadedEditorText = FormatGrid();
            note.Text = message;
        }
        catch (FormatException error)
        {
            raw.Text = text;
            SwitchEditor(true);
            loadedEditorText = raw.Text;
            note.Text = $"Исправьте файл в редакторе. {error.Message}";
        }
    }

    private string ReadText() => File.Exists(path) ? LocalFiles.ReadText(path) : "";

    private void LoadGrid(string input)
    {
        grid.Rows.Clear();
        if (string.IsNullOrWhiteSpace(input))
            return;

        if (resolvers)
        {
            foreach (var resolver in Configuration.ReadResolvers(input))
                grid.Rows.Add(resolver.Address.ToString(), resolver.Template?.AbsoluteUri ?? "",
                    resolver.Group, resolver.Enabled);
        }
        else
        {
            foreach (var name in Configuration.ReadDomains(input))
                grid.Rows.Add(name);
        }
    }

    private void SwitchEditor(bool useRaw)
    {
        raw.Visible = useRaw;
        grid.Visible = !useRaw;
        add.Enabled = remove.Enabled = !useRaw;
        if (up is not null)
            up.Enabled = !useRaw;
        if (down is not null)
            down.Enabled = !useRaw;
    }

    private void Save()
    {
        grid.EndEdit();
        var text = raw.Visible ? raw.Text : FormatGrid();
        if (resolvers)
            Configuration.ReadResolvers(text);
        else
            Configuration.ReadDomains(text);

        if (!string.Equals(ReadText(), loadedText, StringComparison.Ordinal))
            throw new InvalidOperationException("Файл изменился вне приложения. Нажмите «Обновить», чтобы перечитать его.");

        LocalFiles.Save(path, text);
        ShowFile(text, "Список сохранён. Изменения вступят в силу при следующем замере.");
    }

    private string FormatGrid()
    {
        var output = new StringBuilder();
        var lastGroup = "";
        foreach (DataGridViewRow row in grid.Rows)
        {
            var value = Cell(row, 0);
            if (value.Length == 0 || value.Any(char.IsWhiteSpace))
                throw new FormatException($"Запись {row.Index + 1}: заполните первое поле без пробелов.");

            if (!resolvers)
            {
                output.AppendLine(value);
                continue;
            }

            var template = Cell(row, 1);
            var group = Cell(row, 2);
            if (value.StartsWith("//", StringComparison.Ordinal))
                throw new FormatException($"Запись {row.Index + 1}: укажите IPv4-адрес.");
            if (template.Any(char.IsWhiteSpace) || group.Contains('\r') || group.Contains('\n'))
                throw new FormatException($"Запись {row.Index + 1}: проверьте HTTPS-адрес или название группы.");
            if (lastGroup != group)
            {
                output.Append("// ").AppendLine(group);
                lastGroup = group;
            }
            if (row.Cells["enabled"].Value is false)
                output.Append("disabled ");
            output.Append(value).Append(' ').AppendLine(template.Length == 0 ? "null" : template);
        }

        return output.ToString();
    }

    private void MoveRow(int direction)
    {
        grid.EndEdit();
        if (grid.CurrentRow is not { } row)
            return;
        var target = row.Index + direction;
        if (target < 0 || target >= grid.Rows.Count)
            return;

        var values = row.Cells.Cast<DataGridViewCell>().Select(cell => cell.Value ?? "").ToArray();
        grid.Rows.Remove(row);
        grid.Rows.Insert(target, values);
        grid.CurrentCell = grid.Rows[target].Cells[0];
    }

    private static string Cell(DataGridViewRow row, int column) =>
        Convert.ToString(row.Cells[column].Value)?.Trim() ?? "";
}
