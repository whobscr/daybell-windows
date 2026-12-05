using System.Text.Json;
using System.Windows;
using DayBell.Windows.Diagnostics;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public sealed class ChecklistsWindow : UserControl
{
    private readonly Func<Task<PersonalHubClient?>> _clientFactory;
    private readonly ContentControl _pageHost = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox _search = new() { MinWidth = 180, Height = 32, Margin = new Thickness(0, 0, 8, 8), Tag = "Поиск по названиям чек-листов и пунктов" };
    private readonly ComboBox _typeFilter = new() { MinWidth = 140, Height = 32, Margin = new Thickness(0, 0, 8, 8), DisplayMemberPath = "Name", Tag = "Фильтр по типу чек-листа" };
    private readonly TextBox _newTitle = new() { MinWidth = 180, Height = 32, Margin = new Thickness(0, 0, 8, 0), Tag = "Название нового чек-листа" };
    private readonly Button _createChecklistButton = new() { Content = "＋", Width = 36, Height = 32, Padding = new Thickness(0), ToolTip = "Создать чек-лист" };
    private readonly Button _activeTab = new() { Content = "Активные", Margin = new Thickness(0, 0, 6, 8), Padding = new Thickness(12, 5, 12, 5) };
    private readonly Button _archiveTab = new() { Content = "Архив", Margin = new Thickness(0, 0, 6, 8), Padding = new Thickness(12, 5, 12, 5) };
    private List<Row> _rows = [];
    private List<TypeRow> _types = [];
    private Row? _selected;
    private bool _archived;
    private bool _loading;
    private bool _reloadRequested;
    private Guid? _draggedItemId;
    private Guid? _dragTargetItemId;
    private readonly Dictionary<Guid, Grid> _dragLines = [];
    private Popup? _dragGhost;
    private Panel? _dragPanel;
    private Row? _dragRow;
    private Window? _dragWindow;
    private bool _dragStarted;
    private Point _dragPointerStart;
    private int _dragTargetIndex = -1;
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private bool _committingItem;
    private bool _editingChecklistDetails;
    private bool _emptyPlaceholderDismissed;

    public ChecklistsWindow(Func<Task<PersonalHubClient?>> clientFactory)
    {
        _clientFactory = clientFactory;
        Content = _pageHost;
        _search.ToolTip = "Поиск одновременно по названиям чек-листов и пунктов";
        _search.TextChanged += async (_, _) => { if (_selected is null && !_loading) await LoadAsync(); };
        _typeFilter.SelectionChanged += async (_, _) => { if (_selected is null && !_loading) await LoadAsync(); };
        _activeTab.Click += async (_, _) => { _archived = false; await LoadAsync(); };
        _archiveTab.Click += async (_, _) => { _archived = true; await LoadAsync(); };
        _createChecklistButton.Click += async (_, _) => await CreateChecklistAsync();
        _ = LoadAsync();
    }

    private Brush Brush(string key) => (Brush)Application.Current.MainWindow.FindResource(key);
    private static void BindBrush(FrameworkElement element, DependencyProperty property, string key) =>
        element.SetResourceReference(property, key);

    private Button MakeButton(string text, Thickness? margin = null)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = margin ?? new Thickness(0, 0, 6, 8),
        };
        BindBrush(button, Control.ForegroundProperty, "DayBellText");
        BindBrush(button, Control.BackgroundProperty, "DayBellCard");
        BindBrush(button, Control.BorderBrushProperty, "DayBellLine");
        return button;
    }

    private Button MakeIconButton(string glyph, string tooltip)
    {
        var button = MakeButton(glyph, new Thickness(0, 0, 4, 0));
        button.Width = 32;
        button.MinWidth = 32;
        button.MaxWidth = 32;
        button.Height = 30;
        button.Padding = new Thickness(0);
        button.ToolTip = tooltip;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        return button;
    }

    private static void DetachFromParent(FrameworkElement element)
    {
        // These controls are intentionally kept as fields so their state and
        // event handlers survive page rebuilds. Remove them from the previous
        // logical parent before adding them to the newly-created page tree.
        if (element.Parent is Panel parent)
            parent.Children.Remove(element);
    }

    private void BuildListPage()
    {
        DetachFromParent(_search);
        DetachFromParent(_typeFilter);
        DetachFromParent(_activeTab);
        DetachFromParent(_archiveTab);
        DetachFromParent(_newTitle);
        DetachFromParent(_createChecklistButton);
        DetachFromParent(_status);

        var root = new DockPanel { Margin = new Thickness(26, 24, 26, 28), LastChildFill = true };
        var header = new StackPanel();
        var pageTitle = new TextBlock { Text = "Чек-листы", FontSize = 23, FontWeight = FontWeights.SemiBold };
        BindBrush(pageTitle, TextBlock.ForegroundProperty, "DayBellText");
        header.Children.Add(pageTitle);
        var pageSubtitle = new TextBlock { Text = "Покупки, поездки и сборы. Списки хранятся в PersonalHub.", FontSize = 12, Margin = new Thickness(0, 4, 0, 14) };
        BindBrush(pageSubtitle, TextBlock.ForegroundProperty, "DayBellMuted");
        header.Children.Add(pageSubtitle);

        var searchRow = new WrapPanel();
        BindBrush(_search, Control.BackgroundProperty, "DayBellField");
        BindBrush(_search, Control.ForegroundProperty, "DayBellText");
        BindBrush(_search, Control.BorderBrushProperty, "DayBellFieldBorder");
        BindBrush(_typeFilter, Control.BackgroundProperty, "DayBellField");
        BindBrush(_typeFilter, Control.ForegroundProperty, "DayBellText");
        BindBrush(_typeFilter, Control.BorderBrushProperty, "DayBellFieldBorder");
        searchRow.Children.Add(_search);
        searchRow.Children.Add(_typeFilter);
        header.Children.Add(searchRow);

        var tabs = new WrapPanel();
        tabs.Children.Add(_activeTab);
        tabs.Children.Add(_archiveTab);
        var createType = MakeIconButton("＋", "Создать тип чек-листа");
        // Keep the add-type button on the same baseline as the neighboring tabs.
        createType.Margin = new Thickness(0, 0, 6, 8);
        createType.VerticalAlignment = VerticalAlignment.Top;
        createType.Click += async (_, _) => await CreateTypeAsync();
        tabs.Children.Add(createType);
        header.Children.Add(tabs);

        var createRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _newTitle.ToolTip = "Название нового чек-листа";
        BindBrush(_newTitle, Control.BackgroundProperty, "DayBellField");
        BindBrush(_newTitle, Control.ForegroundProperty, "DayBellText");
        BindBrush(_newTitle, Control.BorderBrushProperty, "DayBellFieldBorder");
        createRow.Children.Add(_newTitle);
        BindBrush(_createChecklistButton, Control.ForegroundProperty, "DayBellOnAccent");
        BindBrush(_createChecklistButton, Control.BackgroundProperty, "DayBellAccent");
        createRow.Children.Add(_createChecklistButton);
        DockPanel.SetDock(createRow, Dock.Top);
        root.Children.Add(createRow);

        BindBrush(_status, TextBlock.ForegroundProperty, "DayBellMuted");
        DockPanel.SetDock(_status, Dock.Top);
        root.Children.Add(_status);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var listPanel = new StackPanel();
        foreach (var row in _rows)
        {
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(13, 10, 13, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand
            };
            BindBrush(card, Border.BackgroundProperty, "DayBellCard");
            BindBrush(card, Border.BorderBrushProperty, "DayBellLine");
            var line = new DockPanel();
            var progress = new TextBlock
            {
                Text = row.Items.Count(x => x.Checked) + "/" + row.Items.Length,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            BindBrush(progress, TextBlock.ForegroundProperty, "DayBellMuted");
            DockPanel.SetDock(progress, Dock.Right);
            line.Children.Add(progress);
            var text = new StackPanel();
            text.Children.Add(new TextBlock
            {
                Text = (row.Pinned && row.ArchiveId is null ? "📌 " : "") + (row.ArchiveId is not null ? "[Архив] " : "") + row.Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 14
            });
            var rowTitle = (TextBlock)text.Children[0];
            BindBrush(rowTitle, TextBlock.ForegroundProperty, "DayBellText");
            var rowType = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(row.TypeName) ? "Без типа" : row.TypeName,
                FontSize = 11,
                Margin = new Thickness(0, 3, 0, 0)
            };
            BindBrush(rowType, TextBlock.ForegroundProperty, "DayBellMuted");
            text.Children.Add(rowType);
            line.Children.Add(text);
            card.Child = line;
            card.MouseLeftButtonUp += async (_, _) => await OpenChecklistAsync(row);
            listPanel.Children.Add(card);
        }

        if (_rows.Count == 0)
        {
            var emptyLabel = new TextBlock
            {
                Text = _archived ? "В архиве пока нет чек-листов." : "Здесь пока нет чек-листов.",
                Margin = new Thickness(0, 8, 0, 0)
            };
            BindBrush(emptyLabel, TextBlock.ForegroundProperty, "DayBellMuted");
            listPanel.Children.Add(emptyLabel);
        }

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = listPanel };
        root.Children.Add(scroll);
        _pageHost.Content = root;
        RefreshTabStyles();
    }

    private void RefreshTabStyles()
    {
        StyleTab(_activeTab, !_archived);
        StyleTab(_archiveTab, _archived);
    }

    private void StyleTab(Button button, bool selected)
    {
        BindBrush(button, Control.BackgroundProperty, selected ? "DayBellNavSelected" : "DayBellCard");
        BindBrush(button, Control.ForegroundProperty, selected ? "DayBellAccent" : "DayBellText");
        BindBrush(button, Control.BorderBrushProperty, selected ? "DayBellAccent" : "DayBellLine");
        button.BorderThickness = new Thickness(1);
    }

    private async Task<PersonalHubClient> ClientAsync() =>
        await _clientFactory() ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");

    private async Task LoadAsync()
    {
        if (_loading) { _reloadRequested = true; return; }
        _loading = true;
        try
        {
            _status.Text = "Загрузка…";
            using var client = await ClientAsync();
            var types = await client.GetChecklistTypesAsync();
            _types = types.Select(x => new TypeRow(x.GetProperty("id").GetGuid(), x.GetProperty("name").GetString() ?? "")).ToList();
            var selectedType = (_typeFilter.SelectedItem as TypeRow)?.Id;
            _typeFilter.ItemsSource = _types;
            _typeFilter.SelectedItem = selectedType is null ? null : _types.FirstOrDefault(x => x.Id == selectedType);
            var data = await client.GetChecklistsAsync(string.IsNullOrWhiteSpace(_search.Text) ? (_archived ? "archived" : "active") : "all", _search.Text, selectedType);
            _rows = data.Select(ParseRow).ToList();
            _status.Text = "";
            BuildListPage();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Checklists.Load",
                $"Failed to load checklist list. Archived={_archived}; SearchLength={_search.Text.Length}.", ex);
            _status.Text = ex.Message;
            BuildListPage();
        }
        finally
        {
            _loading = false;
            if (_reloadRequested) { _reloadRequested = false; await LoadAsync(); }
        }
    }

    private async Task OpenChecklistAsync(Row row)
    {
        _selected = row;
        _editingChecklistDetails = false;
        _emptyPlaceholderDismissed = false;
        await ShowDetailAsync();
    }

    private async Task ShowDetailAsync()
    {
        if (_selected is null) return;
        if (_selected.ArchiveId is null && _selected.Items.Length == 0 && !_emptyPlaceholderDismissed)
        {
            var firstItem = new Item(Guid.NewGuid(), "", 1, false, 0);
            _selected = _selected with { Items = [firstItem] };
            _pendingFocusItemId = firstItem.Id;
        }
        var row = _selected;
        var root = new DockPanel { Margin = new Thickness(26, 24, 26, 28), LastChildFill = true };
        var header = new StackPanel();
        var back = new Button
        {
            Content = "\uE72B",
            Width = 36,
            Height = 32,
            Padding = new Thickness(0),
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 16,
            ToolTip = "Назад к чек-листам",
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(back, "Назад к чек-листам");
        BindBrush(back, Control.ForegroundProperty, "DayBellText");
        BindBrush(back, Control.BackgroundProperty, "DayBellCard");
        BindBrush(back, Control.BorderBrushProperty, "DayBellLine");
        back.Click += async (_, e) =>
        {
            e.Handled = true;
            DiagnosticLog.Write("Checklists.Navigation", "Back to checklist list requested.");
            _selected = null;
            _editingChecklistDetails = false;
            try
            {
                await LoadAsync();
                DiagnosticLog.Write("Checklists.Navigation", "Checklist list navigation completed.");
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("Checklists.Navigation", "Checklist list navigation failed.", ex);
                throw;
            }
        };
        header.Children.Add(back);

        var editRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10), Visibility = _editingChecklistDetails ? Visibility.Visible : Visibility.Collapsed };
        var titleLine = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 2) };
        var titleActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (row.ArchiveId is null)
        {
            var pin = MakeIconButton(row.Pinned ? "📌" : "📍", row.Pinned ? "Открепить чек-лист" : "Закрепить чек-лист");
            pin.Click += async (_, _) => await UpdateAsync(row, pinned: !row.Pinned);
            titleActions.Children.Add(pin);
            var archive = MakeIconButton("▣", "Переместить в архив");
            archive.Click += async (_, _) =>
            {
                try { using var client = await ClientAsync(); await client.ArchiveChecklistAsync(row.Id, row.Revision, Guid.NewGuid()); _selected = null; await LoadAsync(); }
                catch (Exception ex) { _status.Text = "Не удалось переместить чек-лист в архив."; }
            };
            titleActions.Children.Add(archive);
            var edit = MakeIconButton("✎", "Изменить название и тип");
            edit.Click += (_, _) =>
            {
                _editingChecklistDetails = !_editingChecklistDetails;
                editRow.Visibility = _editingChecklistDetails ? Visibility.Visible : Visibility.Collapsed;
            };
            titleActions.Children.Add(edit);
        }
        DockPanel.SetDock(titleActions, Dock.Right);
        titleLine.Children.Add(titleActions);
        var title = new TextBlock
        {
            Text = row.Title,
            FontSize = 23,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        BindBrush(title, TextBlock.ForegroundProperty, "DayBellText");
        titleLine.Children.Add(title);
        header.Children.Add(titleLine);

        var typeLabel = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(row.TypeName) ? "Без типа" : row.TypeName,
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 8)
        };
        BindBrush(typeLabel, TextBlock.ForegroundProperty, "DayBellMuted");
        header.Children.Add(typeLabel);

        if (row.ArchiveId is null)
        {
            var titleEditor = new TextBox { Text = row.Title, MinWidth = 180, Height = 30, Margin = new Thickness(0, 0, 6, 0), Tag = "Название чек-листа" };
            BindBrush(titleEditor, Control.BackgroundProperty, "DayBellField");
            BindBrush(titleEditor, Control.ForegroundProperty, "DayBellText");
            BindBrush(titleEditor, Control.BorderBrushProperty, "DayBellFieldBorder");
            var editTypes = new[] { new TypeRow(Guid.Empty, "Без типа") }.Concat(_types).ToArray();
            var typeEditor = new ComboBox { ItemsSource = editTypes, DisplayMemberPath = "Name", SelectedItem = editTypes.FirstOrDefault(x => x.Id == (row.TypeId ?? Guid.Empty)), MinWidth = 130, Height = 30, Margin = new Thickness(0, 0, 6, 0), Tag = "Выберите тип чек-листа" };
            BindBrush(typeEditor, Control.BackgroundProperty, "DayBellField");
            BindBrush(typeEditor, Control.ForegroundProperty, "DayBellText");
            var saveDetails = MakeIconButton("✓", "Сохранить название и тип");
            saveDetails.Click += async (_, _) =>
            {
                var selectedType = typeEditor.SelectedItem as TypeRow;
                _editingChecklistDetails = false;
                await UpdateAsync(row, title: titleEditor.Text.Trim(),
                    typeId: selectedType is null || selectedType.Id == Guid.Empty ? null : selectedType.Id,
                    clearType: selectedType?.Id == Guid.Empty);
            };
            editRow.Children.Add(titleEditor);
            editRow.Children.Add(typeEditor);
            editRow.Children.Add(saveDetails);
            header.Children.Add(editRow);
        }

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        BindBrush(status, TextBlock.ForegroundProperty, "DayBellMuted");
        _detailStatus = status;
        header.Children.Add(status);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var itemPanel = new StackPanel();
        _dragPanel = itemPanel;
        _dragRow = row;
        _dragLines.Clear();
        var ordered = row.Items.OrderBy(x => x.Position).ToList();

        var pendingFocus = _pendingFocusItemId;
        _pendingFocusItemId = null;
        var uncheckedItems = ordered.Where(x => !x.Checked).ToList();
        var checkedItems = ordered.Where(x => x.Checked).ToList();
        AddSection(itemPanel, uncheckedItems, row, status, pendingFocus);
        if (row.ArchiveId is null && row.Items.Length == 0 && _emptyPlaceholderDismissed)
        {
            var addItem = MakeButton("＋ Добавить пункт", new Thickness(0, 8, 0, 0));
            addItem.FontSize = 14;
            addItem.FontWeight = FontWeights.SemiBold;
            addItem.HorizontalAlignment = HorizontalAlignment.Left;
            addItem.Click += async (_, _) =>
            {
                var newItem = new Item(Guid.NewGuid(), "", 1, false, 0);
                _selected = row with { Items = [newItem] };
                _emptyPlaceholderDismissed = false;
                _pendingFocusItemId = newItem.Id;
                await ShowDetailAsync();
            };
            itemPanel.Children.Add(addItem);
        }
        if (checkedItems.Count > 0)
        {
            var sectionDivider = new Border { Height = 1, Margin = new Thickness(0, 9, 0, 9) };
            BindBrush(sectionDivider, Border.BackgroundProperty, "DayBellLine");
            itemPanel.Children.Add(sectionDivider);
            AddSection(itemPanel, checkedItems, row, status, pendingFocus);
        }

        if (row.ArchiveId is not null)
        {
            var copy = MakeIconButton("⧉", "Скопировать в активные");
            copy.Margin = new Thickness(0, 12, 0, 0);
            copy.Click += async (_, _) =>
            {
                try { using var client = await ClientAsync(); await client.CopyArchivedChecklistAsync(row.ArchiveId.Value, null, Guid.NewGuid()); _archived = false; _selected = null; await LoadAsync(); }
                catch (Exception ex) { status.Text = ex.Message; }
            };
            itemPanel.Children.Add(copy);
        }

        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = itemPanel });
        _pageHost.Content = root;
        if (pendingFocus is Guid focusId)
            Dispatcher.BeginInvoke(new Action(() => FindNameEditor(itemPanel, focusId)?.Focus()), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private Guid? _pendingFocusItemId;
    private Item? _pendingNewItem;
    private TextBlock? _detailStatus;

    private void AddSection(Panel panel, List<Item> items, Row row, TextBlock status, Guid? pendingFocus)
    {
        foreach (var item in items)
        {
            var line = new Grid { Margin = new Thickness(0, 2, 0, 2), Tag = item.Id };
            _dragLines[item.Id] = line;
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var drag = new TextBlock { Text = "⠿", FontSize = 19, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Cursor = Cursors.SizeAll, ToolTip = "Перетащите, чтобы изменить порядок" };
            BindBrush(drag, TextBlock.ForegroundProperty, "DayBellMuted");
            drag.MouseLeftButtonDown += (_, e) =>
            {
                if (row.ArchiveId is not null || _dragWindow is not null) return;
                _draggedItemId = item.Id;
                _dragPointerStart = e.GetPosition(Window.GetWindow(this));
                _dragWindow = Window.GetWindow(this);
                if (_dragWindow is null) { _draggedItemId = null; return; }
                // Capture at the window level so move/up events continue even when
                // the pointer leaves the grip, checklist panel, or window content.
                if (!Mouse.Capture(_dragWindow, CaptureMode.SubTree))
                {
                    _dragWindow = null;
                    _draggedItemId = null;
                    return;
                }
                _dragWindow.PreviewMouseMove += OnChecklistDragMouseMove;
                _dragWindow.PreviewMouseLeftButtonUp += OnChecklistDragMouseUp;
                e.Handled = true;
            };
            Grid.SetColumn(drag, 0);
            line.Children.Add(drag);

            var check = new CheckBox { IsChecked = item.Checked, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
            BindBrush(check, Control.ForegroundProperty, item.Checked ? "DayBellMuted" : "DayBellText");
            check.Checked += async (_, _) => await SetCheckedAsync(row, item, true);
            check.Unchecked += async (_, _) => await SetCheckedAsync(row, item, false);
            Grid.SetColumn(check, 1);
            line.Children.Add(check);

            var editor = new TextBox
            {
                Text = item.Name,
                Tag = "Название пункта чек-листа",
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,

                IsReadOnly = row.ArchiveId is not null,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(4, 5, 4, 5),
                Margin = new Thickness(0, 0, 8, 0)
            };
            AutomationProperties.SetAutomationId(editor, item.Id.ToString());
            BindBrush(editor, Control.ForegroundProperty, item.Checked ? "DayBellMuted" : "DayBellText");
            // Enter commits the current editor and rebuilds the detail view. Its
            // subsequent LostKeyboardFocus must not start a second, stale save
            // that can overwrite the newly-created (still local) blank row.
            var committedByEnter = false;
            editor.LostKeyboardFocus += async (_, _) =>
            {
                if (committedByEnter) return;
                var value = editor.Text.Trim();
                if (_committingItem || row.ArchiveId is not null || value == item.Name) return;
                var current = CurrentItems(row).OrderBy(x => x.Position).ToList();
                var index = current.FindIndex(x => x.Id == item.Id);
                if (index < 0) return;
                if (string.IsNullOrWhiteSpace(value))
                    current.RemoveAt(index);
                else
                    current[index] = current[index] with { Name = value };
                await UpdateAsync(row, items: current.Select((x, i) => x with { Position = i }).ToArray());
            };
            editor.PreviewKeyDown += async (_, e) =>
            {
                if (row.ArchiveId is not null) return;
                if (e.Key == Key.Back && string.IsNullOrWhiteSpace(editor.Text))
                {
                    var itemsAfterBackspace = CurrentItems(row).OrderBy(x => x.Position).ToList();
                    // Keep the checklist's only empty row as its editable placeholder.
                    if (itemsAfterBackspace.Count <= 1) return;

                    e.Handled = true;
                    committedByEnter = true; // Prevent LostKeyboardFocus from issuing a stale second save.
                    var backspaceIndex = itemsAfterBackspace.FindIndex(x => x.Id == item.Id);
                    if (backspaceIndex < 0) return;

                    // Empty rows are local-only placeholders, so remove them
                    // immediately without sending an unnecessary server update.
                    itemsAfterBackspace.RemoveAt(backspaceIndex);
                    _pendingNewItem = _pendingNewItem?.Id == item.Id ? null : _pendingNewItem;
                    _pendingFocusItemId = null;
                    _emptyPlaceholderDismissed = itemsAfterBackspace.Count == 0;
                    _selected = row with
                    {
                        Items = itemsAfterBackspace.Select((x, i) => x with { Position = i }).ToArray()
                    };
                    await ShowDetailAsync();
                    return;
                }
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                committedByEnter = true;
                var value = editor.Text.Trim();
                var current = CurrentItems(row).OrderBy(x => x.Position).ToList();
                var index = current.FindIndex(x => x.Id == item.Id);
                if (index < 0) return;
                if (string.IsNullOrWhiteSpace(value))
                {
                    current.RemoveAt(index);
                    _pendingFocusItemId = null;
                    _committingItem = true;
                    try { await UpdateAsync(row, items: current.Select((x, i) => x with { Position = i }).ToArray()); }
                    finally { _committingItem = false; }
                    return;
                }
                current[index] = current[index] with { Name = value };
                _emptyPlaceholderDismissed = false;
                var newItem = new Item(Guid.NewGuid(), "", 1, false, index + 1);
                _pendingFocusItemId = newItem.Id;
                _pendingNewItem = newItem;
                _committingItem = true;
                try { await UpdateAsync(row, items: current.Select((x, i) => x with { Position = i }).ToArray()); }
                finally { _committingItem = false; }
            };
            Grid.SetColumn(editor, 2);
            line.Children.Add(editor);

            if (row.ArchiveId is null)
            {
                var quantity = new TextBox
                {
                    Text = item.Quantity.ToString(),
                    Tag = "Количество пунктов",
                    Width = 34,
                    MinWidth = 34,
                    Height = 30,
                    FontWeight = FontWeights.SemiBold,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Right,
                    Padding = new Thickness(2, 3, 2, 3),
                    Margin = new Thickness(0, 0, 8, 0),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    ToolTip = "Количество"
                };
                BindBrush(quantity, Control.ForegroundProperty, "DayBellMuted");
                quantity.PreviewKeyDown += async (_, e) =>
                {
                    if (e.Key != Key.Enter) return;
                    e.Handled = true;
                    await SaveQuantityAsync(row, item, quantity.Text);
                    Keyboard.ClearFocus();
                };
                quantity.LostKeyboardFocus += async (_, _) => await SaveQuantityAsync(row, item, quantity.Text);
                Grid.SetColumn(quantity, 3);
                line.Children.Add(quantity);

                var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                var minus = MakeButton("−", new Thickness(0, 0, 4, 0));
                var plus = MakeButton("+", new Thickness(0, 0, 4, 0));
                foreach (var button in new[] { minus, plus })
                {
                    button.Width = 32;
                    button.MinWidth = 32;
                    button.MaxWidth = 32;
                    button.Height = 30;
                    button.Padding = new Thickness(0);
                    button.FontSize = 17;
                    button.FontWeight = FontWeights.SemiBold;
                    button.HorizontalAlignment = HorizontalAlignment.Right;
                    button.HorizontalContentAlignment = HorizontalAlignment.Center;
                }
                minus.Click += async (_, _) => await UpdateAsync(row, items: CurrentItems(row).Select(x => x.Id == item.Id ? x with { Quantity = Math.Max(1, x.Quantity - 1) } : x).ToArray());
                plus.Click += async (_, _) => await UpdateAsync(row, items: CurrentItems(row).Select(x => x.Id == item.Id ? x with { Quantity = x.Quantity + 1 } : x).ToArray());
                controls.Children.Add(minus);
                controls.Children.Add(plus);
                var remove = MakeButton("×", new Thickness(0));
                remove.Width = 32;
                remove.MinWidth = 32;
                remove.MaxWidth = 32;
                remove.Height = 30;
                remove.Padding = new Thickness(0);
                remove.FontSize = 17;
                remove.FontWeight = FontWeights.SemiBold;
                remove.Click += async (_, _) => await UpdateAsync(row, items: CurrentItems(row).Where(x => x.Id != item.Id).Select((x, i) => x with { Position = i }).ToArray());
                controls.Children.Add(remove);
                Grid.SetColumn(controls, 4);
                line.Children.Add(controls);
            }



            if (item.Checked)
                line.Opacity = 0.78;
            panel.Children.Add(line);
        }
    }

    private void OnChecklistDragMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggedItemId is not Guid draggedId || _dragWindow is null || _dragPanel is null || _dragRow is null)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _ = FinishChecklistDrag(commit: _dragStarted);
            return;
        }

        var windowPoint = e.GetPosition(_dragWindow);
        if (!_dragStarted)
        {
            if (Math.Abs(windowPoint.X - _dragPointerStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(windowPoint.Y - _dragPointerStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            _dragStarted = true;
            var draggedItem = CurrentItems(_dragRow).FirstOrDefault(x => x.Id == draggedId);
            if (draggedItem is null) { _ = FinishChecklistDrag(false); return; }
            ShowDragGhost(_dragWindow, draggedItem.Name, windowPoint);
            if (_dragLines.TryGetValue(draggedId, out var sourceLine)) sourceLine.Opacity = 0.18;
        }

        MoveDragGhost(windowPoint);
        var panelPoint = e.GetPosition(_dragPanel);
        var itemsById = CurrentItems(_dragRow).ToDictionary(x => x.Id);
        if (!itemsById.TryGetValue(draggedId, out var movingItem)) return;

        var visualOrder = _dragPanel.Children.OfType<Grid>()
            .Where(line => line.Tag is Guid id && _dragLines.ContainsKey(id))
            .Select(line => (Key: (Guid)line.Tag, Line: line))
            .ToList();

        // Checked and unchecked items are rendered in separate sections. Reorder
        // only inside the dragged item's section, otherwise it would jump back
        // across the divider after the page is rebuilt.
        var sectionOrder = visualOrder
            .Where(x => itemsById.TryGetValue(x.Key, out var item) && item.Checked == movingItem.Checked)
            .ToList();
        if (sectionOrder.Count < 2) return;

        // targetIndex is an insertion slot: 0 is before the first row and Count
        // is after the last row. This makes dropping at the bottom work as expected.
        var targetIndex = sectionOrder.Count;
        for (var index = 0; index < sectionOrder.Count; index++)
        {
            // Layout slot coordinates do not include the animated RenderTransform,
            // so the insertion target remains stable while neighboring rows move.
            var slot = LayoutInformation.GetLayoutSlot(sectionOrder[index].Line);
            if (panelPoint.Y < slot.Top + slot.Height / 2)
            {
                targetIndex = index;
                break;
            }
        }

        var sourceIndex = sectionOrder.FindIndex(x => x.Key == draggedId);
        if (sourceIndex < 0 || targetIndex == _dragTargetIndex) return;
        _dragTargetIndex = targetIndex;
        _dragTargetItemId = sectionOrder[Math.Min(targetIndex, sectionOrder.Count - 1)].Key;

        var effectiveIndex = targetIndex - (sourceIndex < targetIndex ? 1 : 0);
        var sourceHeight = Math.Max(sectionOrder[sourceIndex].Line.ActualHeight, 38) + 4;
        for (var index = 0; index < sectionOrder.Count; index++)
        {
            var offset = index == sourceIndex ? 0 :
                sourceIndex < targetIndex && index > sourceIndex && index < targetIndex ? -sourceHeight :
                sourceIndex > targetIndex && index >= targetIndex && index < sourceIndex ? sourceHeight : 0;
            AnimateDragOffset(sectionOrder[index].Line, offset);
        }
    }

    private async void OnChecklistDragMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggedItemId is null) return;
        e.Handled = _dragStarted;
        await FinishChecklistDrag(commit: _dragStarted);
    }

    private async Task FinishChecklistDrag(bool commit)
    {
        var row = _dragRow;
        var draggedId = _draggedItemId;
        var targetId = _dragTargetItemId;
        var wasDragging = _dragStarted;
        var capturedWindow = _dragWindow;
        if (capturedWindow is not null)
        {
            capturedWindow.PreviewMouseMove -= OnChecklistDragMouseMove;
            capturedWindow.PreviewMouseLeftButtonUp -= OnChecklistDragMouseUp;
            if (ReferenceEquals(Mouse.Captured, capturedWindow))
                Mouse.Capture(null);
        }
        _dragWindow = null;
        _dragStarted = false;

        if (commit && wasDragging && row is not null &&
            draggedId is Guid movingId && targetId is Guid destinationId && movingId != destinationId)
        {
            var current = CurrentItems(row).OrderBy(x => x.Position).ToList();
            var movingItem = current.FirstOrDefault(x => x.Id == movingId);
            if (movingItem is not null)
            {
                var section = current.Where(x => x.Checked == movingItem.Checked).ToList();
                var from = section.FindIndex(x => x.Id == movingId);
                if (from >= 0 && _dragTargetIndex >= 0)
                {
                    var insertionIndex = _dragTargetIndex - (from < _dragTargetIndex ? 1 : 0);
                    insertionIndex = Math.Clamp(insertionIndex, 0, section.Count - 1);
                    if (insertionIndex != from)
                    {
                        var moving = section[from];
                        section.RemoveAt(from);
                        section.Insert(insertionIndex, moving);

                        // Persist the same section order that the UI displays:
                        // unchecked first, then checked, with each section internally ordered.
                        var uncheckedItems = movingItem.Checked
                            ? current.Where(x => !x.Checked).ToList()
                            : section;
                        var checkedItems = movingItem.Checked
                            ? section
                            : current.Where(x => x.Checked).ToList();
                        var reordered = uncheckedItems.Concat(checkedItems).ToList();

                        EndDragPreview();
                        _draggedItemId = null;
                        _dragTargetIndex = -1;
                        await UpdateAsync(row, items: reordered.Select((x, i) => x with { Position = i }).ToArray());
                        return;
                    }
                }
            }
        }

        EndDragPreview();
        _draggedItemId = null;
        _dragTargetIndex = -1;
    }

    private void ShowDragGhost(FrameworkElement target, string itemName, Point position)
    {
        var preview = new Border
        {
            Background = Brush("DayBellCard"),
            BorderBrush = Brush("DayBellAccent"),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 9, 14, 9),
            MinWidth = 180,
            MaxWidth = 420,
            Opacity = 0.94,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.22 },
            Child = new TextBlock { Text = itemName, Foreground = Brush("DayBellText"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }
        };
        _dragGhost = new Popup
        {
            Child = preview,
            PlacementTarget = target,
            Placement = PlacementMode.Relative,
            HorizontalOffset = position.X + 18,
            VerticalOffset = position.Y + 18,
            AllowsTransparency = true,
            StaysOpen = true,
            IsHitTestVisible = false,
            IsOpen = true
        };
    }

    private void MoveDragGhost(Point position)
    {
        if (_dragGhost is null) return;
        _dragGhost.HorizontalOffset = position.X + 18;
        _dragGhost.VerticalOffset = position.Y + 18;
    }

    private void PreviewReorder(Guid targetId)
    {
        if (_draggedItemId is not Guid draggedId || draggedId == targetId || _dragTargetItemId == targetId) return;
        var ordered = CurrentItems(_selected ?? throw new InvalidOperationException("Checklist is not selected."))
            .OrderBy(x => x.Position).ToList();
        var from = ordered.FindIndex(x => x.Id == draggedId);
        var to = ordered.FindIndex(x => x.Id == targetId);
        if (from < 0 || to < 0) return;
        _dragTargetItemId = targetId;
        var sourceHeight = _dragLines.TryGetValue(draggedId, out var sourceLine)
            ? Math.Max(sourceLine.ActualHeight, sourceLine.DesiredSize.Height) + 4
            : 42;
        for (var index = 0; index < ordered.Count; index++)
        {
            if (!_dragLines.TryGetValue(ordered[index].Id, out var line)) continue;
            var offset = index > from && index <= to ? -sourceHeight : index < from && index >= to ? sourceHeight : 0;
            AnimateDragOffset(line, offset);
        }
    }

    private static void AnimateDragOffset(FrameworkElement element, double offset)
    {
        if (element.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            element.RenderTransform = transform;
        }
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation
        {
            To = offset,
            Duration = TimeSpan.FromMilliseconds(135),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void EndDragPreview()
    {
        if (_dragGhost is not null)
        {
            _dragGhost.IsOpen = false;
            _dragGhost.Child = null;
            _dragGhost = null;
        }
        foreach (var line in _dragLines.Values)
        {
            line.Opacity = 1;
            AnimateDragOffset(line, 0);
        }
        _dragTargetItemId = null;
        _draggedItemId = null;
    }

    private static TextBox? FindNameEditor(DependencyObject root, Guid id)
    {
        if (root is TextBox textBox && AutomationProperties.GetAutomationId(textBox) == id.ToString()) return textBox;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindNameEditor(VisualTreeHelper.GetChild(root, i), id);
            if (found is not null) return found;
        }
        return null;
    }

    private Item[] CurrentItems(Row row) => (_selected?.Id == row.Id ? _selected.Items : row.Items);

    private async Task SaveQuantityAsync(Row row, Item item, string text)
    {
        if (!int.TryParse(text.Trim(), out var value) || value < 1)
        {
            if (_selected?.Id == row.Id)
                await ShowDetailAsync();
            return;
        }
        var current = CurrentItems(row);
        var existing = current.FirstOrDefault(x => x.Id == item.Id);
        if (existing is null || existing.Quantity == value) return;
        await UpdateAsync(row, items: current.Select(x => x.Id == item.Id ? x with { Quantity = value } : x).ToArray());
    }

    private async Task SetCheckedAsync(Row row, Item item, bool value) =>
        await UpdateAsync(row, items: CurrentItems(row).Select(x => x.Id == item.Id ? x with { Checked = value } : x).ToArray());

    private async Task UpdateAsync(Row row, Item[]? items = null, bool? pinned = null, string? title = null, Guid? typeId = null, bool clearType = false)
    {
        await _updateLock.WaitAsync();
        try
        {
            var latest = _selected?.Id == row.Id ? _selected : row;
            using var client = await ClientAsync();
            var source = items ?? latest.Items;
            var payload = source.Where(x => !string.IsNullOrWhiteSpace(x.Name)).OrderBy(x => x.Position).Select((x, index) => (object)new Dictionary<string, object?>
            {
                ["id"] = x.Id, ["name"] = x.Name.Trim(), ["quantity"] = x.Quantity, ["checked"] = x.Checked, ["position"] = index
            }).ToArray();
            var result = await client.UpdateChecklistAsync(latest.Id, latest.Revision, title, typeId, pinned, items is null ? null : payload, Guid.NewGuid(), clearType);
            _selected = ParseRow(result);
            if (_pendingNewItem is not null)
            {
                // The blank editor is intentionally not sent to PersonalHub.
                // Insert it at its requested position in the server response;
                // appending it would leave duplicate Position values and stable
                // ordering would place it after the following checklist item.
                var updatedItems = _selected.Items.OrderBy(x => x.Position).ToList();
                var insertionIndex = Math.Clamp(_pendingNewItem.Position, 0, updatedItems.Count);
                updatedItems.Insert(insertionIndex, _pendingNewItem);
                _selected = _selected with
                {
                    Items = updatedItems.Select((item, index) => item with { Position = index }).ToArray()
                };
                _pendingNewItem = null;
            }
            await ShowDetailAsync();
            _status.Text = "";
        }
        catch (Exception ex)
        {
            _pendingNewItem = null;
            if (ex.Message.Contains("revision_conflict", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("409", StringComparison.OrdinalIgnoreCase))
            {
                if (_detailStatus is not null) _detailStatus.Text = "Чек-лист был изменён на другом устройстве. Загружаю актуальную версию.";
                try
                {
                    using var client = await ClientAsync();
                    var latestRows = await client.GetChecklistsAsync("all");
                    var latest = latestRows.Select(ParseRow).FirstOrDefault(x => x.Id == row.Id);
                    if (latest is not null && _selected?.Id == row.Id)
                    {
                        _selected = latest;
                        await ShowDetailAsync();
                        if (_detailStatus is not null) _detailStatus.Text = "Изменения обновлены с сервера. Повторите последнее действие.";
                    }
                }
                catch { if (_detailStatus is not null) _detailStatus.Text = "Не удалось обновить чек-лист. Проверьте соединение с PersonalHub."; }
            }
            else
            {
                var message = ex is PersonalHubConnectionException
                    ? "Не удалось сохранить чек-лист. Проверьте соединение с PersonalHub и повторите действие."
                    : ex.Message;
                if (_detailStatus is not null) _detailStatus.Text = message;
                else _status.Text = message;
            }
        }
        finally { _updateLock.Release(); }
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
        BindBrush(dialog, Control.BackgroundProperty, "DayBellSurface");
        var input = new TextBox { Margin = new Thickness(12), Height = 28, Tag = "Название нового типа" };
        BindBrush(input, Control.BackgroundProperty, "DayBellField");
        BindBrush(input, Control.ForegroundProperty, "DayBellText");
        var save = MakeButton("Создать", new Thickness(12));
        save.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new StackPanel();
        panel.Children.Add(input);
        panel.Children.Add(save);
        dialog.Content = panel;
        save.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return;
            try { using var client = await ClientAsync(); await client.CreateChecklistTypeAsync(input.Text.Trim()); dialog.DialogResult = true; await LoadAsync(); }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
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
