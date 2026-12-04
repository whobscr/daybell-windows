using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public sealed class ChecklistsWindow : UserControl
{
    private readonly Func<Task<PersonalHubClient?>> _clientFactory;
    private readonly TextBox _search = new() { MinWidth = 180, Margin = new Thickness(0, 0, 8, 8) };
    private readonly ComboBox _typeFilter = new() { MinWidth = 140, Margin = new Thickness(0, 0, 8, 8), DisplayMemberPath = "Name" };
    private readonly ListBox _list = new() { MinHeight = 180, Margin = new Thickness(0, 8, 0, 8) };
    private readonly StackPanel _content = new();
    private readonly TextBlock _status = new() { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBox _newTitle = new() { MinWidth = 180, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _createChecklistButton = new() { Content = "Создать чек-лист", Padding = new Thickness(12, 5, 12, 5) };
    private readonly Button _activeTab = new() { Content = "Активные", Margin = new Thickness(0, 0, 6, 8) };
    private readonly Button _archiveTab = new() { Content = "Архив", Margin = new Thickness(0, 0, 6, 8) };
    private List<Row> _rows = [];
    private List<TypeRow> _types = [];
    private Row? _selected;
    private bool _archived;
    private bool _loading;
    private bool _reloadRequested;

    public ChecklistsWindow(Func<Task<PersonalHubClient?>> clientFactory)
    {
        _clientFactory = clientFactory;
        BuildLayout();
        _ = LoadAsync();
    }

    private void BuildLayout()
    {
        var root = new DockPanel { Margin = new Thickness(26, 24, 26, 28) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "Чек-листы", FontSize = 23, FontWeight = FontWeights.SemiBold, Foreground = Brush("DayBellText") });
        header.Children.Add(new TextBlock { Text = "Покупки, поездки и сборы. Списки хранятся в PersonalHub.", FontSize = 12, Foreground = Brush("DayBellMuted"), Margin = new Thickness(0, 4, 0, 14) });
        var searchRow = new WrapPanel();
        _search.Height = 32;
        _search.ToolTip = "Поиск одновременно по названиям чек-листов и пунктов";
        _search.TextChanged += (_, _) => { if (_selected is null) _ = LoadAsync(); };
        searchRow.Children.Add(_search);
        _typeFilter.Height = 32;
        _typeFilter.SelectionChanged += async (_, _) => { if (_selected is null && !_loading) await LoadAsync(); };
        searchRow.Children.Add(_typeFilter);
        var tabs = new WrapPanel();
        _activeTab.Click += async (_, _) => { _archived = false; _selected = null; await LoadAsync(); };
        _archiveTab.Click += async (_, _) => { _archived = true; _selected = null; await LoadAsync(); };
        tabs.Children.Add(_activeTab);
        tabs.Children.Add(_archiveTab);
        var createType = new Button { Content = "＋ Тип", Margin = new Thickness(0, 0, 6, 8), Padding = new Thickness(12, 5, 12, 5) };
        createType.Click += async (_, _) => await CreateTypeAsync();
        tabs.Children.Add(createType);
        header.Children.Add(searchRow);
        header.Children.Add(tabs);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var createRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _newTitle.Height = 32;
        _newTitle.ToolTip = "Название нового чек-листа";
        createRow.Children.Add(_newTitle);
        _createChecklistButton.Click += async (_, _) => await CreateChecklistAsync();
        createRow.Children.Add(_createChecklistButton);
        DockPanel.SetDock(createRow, Dock.Top);
        root.Children.Add(createRow);
        DockPanel.SetDock(_status, Dock.Top);
        root.Children.Add(_status);
        _content.Children.Add(_list);
        root.Children.Add(_content);
        Content = root;
        RefreshTabStyles();
    }

    private Brush Brush(string key) => (Brush)Application.Current.MainWindow.FindResource(key);
    private void RefreshTabStyles()
    {
        _activeTab.Background = !_archived ? Brush("DayBellNavSelected") : Brushes.Transparent;
        _archiveTab.Background = _archived ? Brush("DayBellNavSelected") : Brushes.Transparent;
    }

    private async Task<PersonalHubClient> ClientAsync() =>
        await _clientFactory() ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");

    private async Task LoadAsync()
    {
        if (_selected is not null) return;
        if (_loading) { _reloadRequested = true; return; }
        _loading = true;
        try
        {
            _status.Text = "Загрузка…";
            _content.Children.Clear();
            _content.Children.Add(_list);
            using var client = await ClientAsync();
            var types = await client.GetChecklistTypesAsync();
            _types = types.Select(x => new TypeRow(x.GetProperty("id").GetGuid(), x.GetProperty("name").GetString() ?? "")).ToList();
            var selectedType = (_typeFilter.SelectedItem as TypeRow)?.Id;
            _typeFilter.ItemsSource = _types;
            _typeFilter.SelectedItem = selectedType is null ? null : _types.FirstOrDefault(x => x.Id == selectedType);
            var data = await client.GetChecklistsAsync(string.IsNullOrWhiteSpace(_search.Text) ? (_archived ? "archived" : "active") : "all", _search.Text, selectedType);
            _rows = data.Select(ParseRow).ToList();
            _list.ItemsSource = _rows.Select(x => (x.Pinned && x.ArchiveId is null ? "📌 " : "") + (x.ArchiveId is not null ? "[Архив] " : "") + x.Title + "   ·   " +
                x.TypeName + "   ·   " + x.Items.Count(i => i.Checked) + "/" + x.Items.Length).ToArray();
            _list.Visibility = Visibility.Visible;
            _list.SelectionChanged -= ListSelectionChanged;
            _list.SelectionChanged += ListSelectionChanged;
            _status.Text = _rows.Count == 0 ? "Здесь пока нет чек-листов." : "";
            RefreshTabStyles();
            ShowCreateControls(!_archived);
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _loading = false; if (_reloadRequested) { _reloadRequested = false; await LoadAsync(); } }
    }

    private async void ListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _rows.Count) return;
        _selected = _rows[_list.SelectedIndex];
        await ShowDetailAsync();
    }

    private void ShowCreateControls(bool visible)
    {
        _newTitle.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _createChecklistButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ShowDetailAsync()
    {
        if (_selected is null) return;
        _content.Children.Clear();
        var row = _selected;
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var back = new Button { Content = "‹ К списку", Padding = new Thickness(10, 5, 10, 5) };
        back.Click += async (_, _) => { _selected = null; _list.SelectedIndex = -1; _content.Children.Clear(); _content.Children.Add(_list); await LoadAsync(); };
        heading.Children.Add(back);
        var title = new TextBlock { Text = row.Title + (string.IsNullOrWhiteSpace(row.TypeName) ? "" : " · " + row.TypeName), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 5, 0, 0) };
        heading.Children.Add(title);
        _content.Children.Add(heading);
        if (row.ArchiveId is null)
        {
            var editRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var titleEditor = new TextBox { Text = row.Title, MinWidth = 180, Height = 30, Margin = new Thickness(0, 0, 6, 0) };
            var editTypes = new[] { new TypeRow(Guid.Empty, "Без типа") }.Concat(_types).ToArray();
            var typeEditor = new ComboBox { ItemsSource = editTypes, DisplayMemberPath = "Name", SelectedItem = editTypes.FirstOrDefault(x => x.Id == (row.TypeId ?? Guid.Empty)), MinWidth = 130, Height = 30, Margin = new Thickness(0, 0, 6, 0) };
            var saveDetails = new Button { Content = "Сохранить название и тип" };
            saveDetails.Click += async (_, _) =>
            {
                var selectedType = typeEditor.SelectedItem as TypeRow;
                await UpdateAsync(row, title: titleEditor.Text.Trim(),
                    typeId: selectedType is null || selectedType.Id == Guid.Empty ? null : selectedType.Id,
                    clearType: selectedType?.Id == Guid.Empty);
            };
            editRow.Children.Add(titleEditor); editRow.Children.Add(typeEditor); editRow.Children.Add(saveDetails);
            _content.Children.Add(editRow);
            var actions = new WrapPanel();
            var pin = new Button { Content = row.Pinned ? "Открепить" : "Закрепить", Margin = new Thickness(0, 0, 6, 8) };
            pin.Click += async (_, _) => await UpdateAsync(row, pinned: !row.Pinned);
            actions.Children.Add(pin);
            var archive = new Button { Content = "В архив", Margin = new Thickness(0, 0, 6, 8) };
            archive.Click += async (_, _) =>
            {
                try { using var client = await ClientAsync(); await client.ArchiveChecklistAsync(row.Id, row.Revision, Guid.NewGuid()); _selected = null; await LoadAsync(); }
                catch (Exception ex) { _status.Text = ex.Message; }
            };
            actions.Children.Add(archive);
            _content.Children.Add(actions);
            var addRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
            var name = new TextBox { MinWidth = 190, Height = 30, ToolTip = "Название пункта" };
            var quantity = new TextBox { Text = "1", Width = 58, Height = 30, Margin = new Thickness(6, 0, 6, 0), ToolTip = "Количество" };
            var add = new Button { Content = "Добавить пункт" };
            add.Click += async (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(name.Text)) return;
                if (row.Items.Any(x => string.Equals(x.Name, name.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                { _status.Text = "Пункт уже существует — измените его количество."; return; }
                var count = int.TryParse(quantity.Text, out var parsed) ? Math.Max(1, parsed) : 1;
                var items = row.Items.Append(new Item(Guid.NewGuid(), name.Text.Trim(), count, false, row.Items.Length)).ToArray();
                await UpdateAsync(row, items: items);
            };
            addRow.Children.Add(name); addRow.Children.Add(quantity); addRow.Children.Add(add);
            _content.Children.Add(addRow);
            var suggestionPanel = new WrapPanel();
            _content.Children.Add(suggestionPanel);
            name.TextChanged += async (_, _) =>
            {
                suggestionPanel.Children.Clear();
                if (name.Text.Length < 2) return;
                try
                {
                    using var client = await ClientAsync();
                    var suggestions = await client.GetChecklistSuggestionsAsync(name.Text);
                    foreach (var suggestion in suggestions.Take(5))
                    {
                        var suggestedName = suggestion.GetProperty("name").GetString() ?? "";
                        var button = new Button { Content = suggestedName, Margin = new Thickness(0, 0, 5, 5), Padding = new Thickness(8, 3, 8, 3) };
                        button.Click += (_, _) => name.Text = suggestedName;
                        suggestionPanel.Children.Add(button);
                    }
                }
                catch { }
            };
        }
        foreach (var item in row.Items.OrderBy(x => x.Checked).ThenBy(x => x.Position))
        {
            var line = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var check = new CheckBox { IsChecked = item.Checked, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
            check.Checked += async (_, _) => await SetCheckedAsync(row, item, true);
            check.Unchecked += async (_, _) => await SetCheckedAsync(row, item, false);
            line.Children.Add(check);
            var itemLabel = new TextBlock { Text = item.Name, VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Foreground = item.Checked ? Brush("DayBellMuted") : Brush("DayBellText") };
            if (item.Checked) itemLabel.TextDecorations = TextDecorations.Strikethrough;
            line.Children.Add(itemLabel);
            var count = new TextBlock { Text = "× " + item.Quantity, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
            DockPanel.SetDock(count, Dock.Right); line.Children.Add(count);
            if (row.ArchiveId is null)
            {
                var plus = new Button { Content = "+", Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(3, 0, 0, 0) };
                plus.Click += async (_, _) => await UpdateAsync(row, items: row.Items.Select(x => x.Id == item.Id ? x with { Quantity = x.Quantity + 1 } : x).ToArray());
                var minus = new Button { Content = "−", Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(3, 0, 0, 0) };
                minus.Click += async (_, _) => await UpdateAsync(row, items: row.Items.Select(x => x.Id == item.Id ? x with { Quantity = Math.Max(1, x.Quantity - 1) } : x).ToArray());
                DockPanel.SetDock(minus, Dock.Right); line.Children.Add(minus);
                DockPanel.SetDock(plus, Dock.Right); line.Children.Add(plus);
            }
            _content.Children.Add(line);
            _content.Children.Add(new Separator { Margin = new Thickness(0, 2, 0, 2) });
        }
        if (row.ArchiveId is not null)
        {
            var copy = new Button { Content = "Скопировать в активные", Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
            copy.Click += async (_, _) =>
            {
                try { using var client = await ClientAsync(); await client.CopyArchivedChecklistAsync(row.ArchiveId.Value, null, Guid.NewGuid()); _archived = false; _selected = null; await LoadAsync(); }
                catch (Exception ex) { _status.Text = ex.Message; }
            };
            _content.Children.Add(copy);
        }
    }

    private async Task SetCheckedAsync(Row row, Item item, bool value) =>
        await UpdateAsync(row, items: row.Items.Select(x => x.Id == item.Id ? x with { Checked = value } : x).ToArray());

    private async Task UpdateAsync(Row row, Item[]? items = null, bool? pinned = null, string? title = null, Guid? typeId = null, bool clearType = false)
    {
        try
        {
            using var client = await ClientAsync();
            var payload = (items ?? row.Items).Select((x, index) => (object)new Dictionary<string, object?>
            {
                ["id"] = x.Id, ["name"] = x.Name, ["quantity"] = x.Quantity, ["checked"] = x.Checked, ["position"] = index
            }).ToArray();
            var result = await client.UpdateChecklistAsync(row.Id, row.Revision, title, typeId, pinned, items is null ? null : payload, Guid.NewGuid(), clearType);
            _selected = ParseRow(result);
            await ShowDetailAsync();
            _status.Text = "";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task CreateChecklistAsync()
    {
        if (string.IsNullOrWhiteSpace(_newTitle.Text)) return;
        try
        {
            using var client = await ClientAsync();
            var type = _typeFilter.SelectedItem as TypeRow;
            await client.CreateChecklistAsync(_newTitle.Text.Trim(), type?.Id, false, [], Guid.NewGuid());
            _newTitle.Clear();
            await LoadAsync();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task CreateTypeAsync()
    {
        var dialog = new Window { Title = "Новый тип чек-листа", Width = 340, Height = 150, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), ResizeMode = ResizeMode.NoResize };
        var input = new TextBox { Margin = new Thickness(12), Height = 28 };
        var save = new Button { Content = "Создать", Margin = new Thickness(12), Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel(); panel.Children.Add(input); panel.Children.Add(save); dialog.Content = panel;
        save.Click += async (_, _) => { if (string.IsNullOrWhiteSpace(input.Text)) return; try { using var client = await ClientAsync(); await client.CreateChecklistTypeAsync(input.Text.Trim()); dialog.DialogResult = true; await LoadAsync(); } catch (Exception ex) { _status.Text = ex.Message; } };
        dialog.ShowDialog();
    }

    private static Row ParseRow(JsonElement json)
    {
        var items = json.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(x => new Item(x.GetProperty("id").GetGuid(), x.GetProperty("name").GetString() ?? "", x.GetProperty("quantity").GetInt32(), x.GetProperty("checked").GetBoolean(), x.GetProperty("position").GetInt32())).ToArray()
            : [];
        return new Row(
            json.TryGetProperty("id", out var id) ? id.GetGuid() : Guid.Empty,
            json.TryGetProperty("archive_id", out var archive) && archive.ValueKind == JsonValueKind.String ? archive.GetGuid() : null,
            json.GetProperty("title").GetString() ?? "",
            json.TryGetProperty("type_id", out var typeId) && typeId.ValueKind == JsonValueKind.String ? typeId.GetGuid() : null,
            json.TryGetProperty("type_name", out var typeName) && typeName.ValueKind == JsonValueKind.String ? typeName.GetString() ?? "" : "",
            json.TryGetProperty("revision", out var revision) ? revision.GetInt32() : 0,
            json.TryGetProperty("pinned", out var pinned) && pinned.GetBoolean(), items);
    }

    private sealed record TypeRow(Guid Id, string Name);
    private sealed record Item(Guid Id, string Name, int Quantity, bool Checked, int Position);
    private sealed record Row(Guid Id, Guid? ArchiveId, string Title, Guid? TypeId, string TypeName, int Revision, bool Pinned, Item[] Items);
}
