using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class MeetingTypesWindow : System.Windows.Controls.UserControl
{
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private PersonalHubClient? _client;
    private PersonalHubCalendarSettingsDto _settings = new(false, 0, null);
    private bool _loading;
    private bool _initialized;
    private MeetingTypeItem? _selected;

    public MeetingTypesWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (_initialized) return;
            _initialized = true;
            await LoadAsync();
        };
        
    }

    private async Task EnsureClientAsync()
    {
        if (_client is not null) return;
        var credentials = await _credentialStore.LoadFreshAsync()
            ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");
        _client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
    }

    private async Task LoadAsync()
    {
        try
        {
            _loading = true;
            StatusText.Text = "Загружаем типы встреч и настройки…";
            await EnsureClientAsync();
            var types = await _client!.GetMeetingTypesAsync();
            _settings = await _client.GetCalendarSettingsAsync();
            TypesList.ItemsSource = types.Where(x => x.DeletedAt is null)
                .Select(x => new MeetingTypeItem(x)).ToArray();
            RequireTypeCheckBox.IsChecked = _settings.RequireMeetingType;
            StatusText.Text = $"Загружено типов: {TypesList.Items.Count}.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; }
    }

    private void TypesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TypesList.SelectedItem is not MeetingTypeItem item) return;
        _selected = item;
        NameBox.Text = item.Name;
        ColorBox.Text = item.Color ?? "";
        SaveButton.Content = "Сохранить";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var color = string.IsNullOrWhiteSpace(ColorBox.Text) ? null : ColorBox.Text.Trim();
        if (name.Length is < 1 or > 80) { StatusText.Text = "Название должно содержать от 1 до 80 символов."; return; }
        if (color is not null && !IsValidColor(color)) { StatusText.Text = "Цвет укажите в формате #RRGGBB или #AARRGGBB."; return; }
        try
        {
            await EnsureClientAsync();
            StatusText.Text = "Сохраняем тип…";
            if (_selected is null)
                await _client!.CreateMeetingTypeAsync(name, color, Guid.NewGuid());
            else
                await _client!.UpdateMeetingTypeAsync(_selected.Id, name, color, _selected.Revision, Guid.NewGuid());
            _selected = null;
            NameBox.Clear(); ColorBox.Clear(); SaveButton.Content = "Добавить";
            await LoadAsync();
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MeetingTypeItem item) return;
        if (System.Windows.MessageBox.Show(Window.GetWindow(this), $"Удалить тип «{item.Name}»? У существующих встреч этот тип будет сброшен.",
                "Удаление типа", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            await EnsureClientAsync();
            await _client!.DeleteMeetingTypeAsync(item.Id, item.Revision, Guid.NewGuid());
            if (_selected?.Id == item.Id) { _selected = null; NameBox.Clear(); ColorBox.Clear(); SaveButton.Content = "Добавить"; }
            await LoadAsync();
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private async void RequireType_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var value = RequireTypeCheckBox.IsChecked == true;
        try
        {
            await EnsureClientAsync();
            StatusText.Text = "Сохраняем настройку…";
            _settings = await _client!.UpdateCalendarSettingsAsync(value, _settings.Revision, Guid.NewGuid());
            StatusText.Text = value ? "Теперь сервер требует тип встречи при создании." : "Создание встреч без типа разрешено.";
        }
        catch (Exception exception)
        {
            _loading = true;
            RequireTypeCheckBox.IsChecked = _settings.RequireMeetingType;
            _loading = false;
            StatusText.Text = exception.Message;
        }
    }

    private static bool IsValidColor(string value)
    {
        if (value.Length is not (7 or 9) || value[0] != '#') return false;
        return value.Skip(1).All(Uri.IsHexDigit);
    }
}

public sealed class MeetingTypeItem(PersonalHubMeetingTypeDto dto)
{
    public Guid Id => dto.Id;
    public string Name => dto.Name;
    public string? Color => dto.Color;
    public int Revision => dto.Revision;
    public System.Windows.Media.Brush ColorBrush
    {
        get
        {
            try { return new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Color ?? "#5267C8")); }
            catch { return System.Windows.Media.Brushes.SlateBlue; }
        }
    }
}
