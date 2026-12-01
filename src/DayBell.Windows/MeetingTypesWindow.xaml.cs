using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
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
    private bool _updatingColor;
    private bool _isSelectingSpectrum;
    private MeetingTypeItem? _selected;
    private double _saturation = 0.62;
    private double _brightness = 0.88;
    private Color _selectedColor = Color.FromRgb(139, 92, 246);

    public MeetingTypesWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (_initialized) return;
            _initialized = true;
            SetColor(_selectedColor, updateHue: true);
            await LoadAsync();
        };
    }

    private async Task EnsureClientAsync()
    {
        if (_client is not null) return;
        var credentials = await _credentialStore.LoadAsync()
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
        if (item.Color is not null && TryParseColor(item.Color, out var color))
            SetColor(color, updateHue: true);
        else
            SetColor(Color.FromRgb(82, 103, 200), updateHue: true);
        SaveButton.Content = "Сохранить";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var color = string.IsNullOrWhiteSpace(HexColorBox.Text) ? null : HexColorBox.Text.Trim();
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
            NameBox.Clear();
            SetColor(Color.FromRgb(139, 92, 246), updateHue: true);
            SaveButton.Content = "Добавить";
            TypesList.SelectedItem = null;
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
            if (_selected?.Id == item.Id)
            {
                _selected = null;
                NameBox.Clear();
                SetColor(Color.FromRgb(139, 92, 246), updateHue: true);
                SaveButton.Content = "Добавить";
            }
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

    private void HueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _updatingColor) return;
        HueSurface.Background = new SolidColorBrush(HsvToColor(HueSlider.Value, 1, 1));
        UpdateSelectedColor();
    }

    private void SaturationValue_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isSelectingSpectrum = true;
        SaturationValueBorder.CaptureMouse();
        UpdateSpectrumSelection(e);
    }

    private void SaturationValue_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isSelectingSpectrum && e.LeftButton == MouseButtonState.Pressed)
            UpdateSpectrumSelection(e);
    }

    private void SaturationValue_MouseUp(object sender, MouseButtonEventArgs e)
    {
        UpdateSpectrumSelection(e);
        _isSelectingSpectrum = false;
        SaturationValueBorder.ReleaseMouseCapture();
    }

    private void UpdateSpectrumSelection(MouseEventArgs e)
    {
        var point = e.GetPosition(SaturationValueBorder);
        _saturation = Math.Clamp(point.X / Math.Max(1, SaturationValueBorder.ActualWidth), 0, 1);
        _brightness = 1 - Math.Clamp(point.Y / Math.Max(1, SaturationValueBorder.ActualHeight), 0, 1);
        ColorSelector.Margin = new Thickness(
            _saturation * SaturationValueBorder.ActualWidth - 6,
            (1 - _brightness) * SaturationValueBorder.ActualHeight - 6, 0, 0);
        UpdateSelectedColor();
    }

    private void PresetColor_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string value && TryParseColor(value, out var color))
            SetColor(color, updateHue: true);
    }

    private void HexColorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingColor || !IsLoaded) return;
        if (TryParseColor(HexColorBox.Text, out var color))
            SetColor(color, updateHue: true, updateHex: false);
    }

    private void HexColorBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (TryParseColor(HexColorBox.Text, out var color))
            SetColor(color, updateHue: true);
    }

    private void SetColor(Color color, bool updateHue, bool updateHex = true)
    {
        _selectedColor = color;
        var (hue, saturation, brightness) = ColorToHsv(color);
        _saturation = saturation;
        _brightness = brightness;
        _updatingColor = true;
        if (updateHue) HueSlider.Value = hue;
        if (updateHex) HexColorBox.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        ColorPreview.Background = new SolidColorBrush(color);
        HueSurface.Background = new SolidColorBrush(HsvToColor(HueSlider.Value, 1, 1));
        ColorSelector.Margin = new Thickness(
            _saturation * Math.Max(1, SaturationValueBorder.ActualWidth) - 6,
            (1 - _brightness) * Math.Max(1, SaturationValueBorder.ActualHeight) - 6, 0, 0);
        _updatingColor = false;
    }

    private void UpdateSelectedColor()
    {
        _selectedColor = HsvToColor(HueSlider.Value, _saturation, _brightness);
        _updatingColor = true;
        HexColorBox.Text = $"#{_selectedColor.R:X2}{_selectedColor.G:X2}{_selectedColor.B:X2}";
        ColorPreview.Background = new SolidColorBrush(_selectedColor);
        _updatingColor = false;
    }

    private static Color HsvToColor(double hue, double saturation, double value)
    {
        var chroma = value * saturation;
        var x = chroma * (1 - Math.Abs((hue / 60d % 2) - 1));
        var m = value - chroma;
        (double r, double g, double b) = hue switch
        {
            < 60 => (chroma, x, 0d),
            < 120 => (x, chroma, 0d),
            < 180 => (0d, chroma, x),
            < 240 => (0d, x, chroma),
            < 300 => (x, 0d, chroma),
            _ => (chroma, 0d, x)
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    private static (double Hue, double Saturation, double Value) ColorToHsv(Color color)
    {
        var r = color.R / 255d; var g = color.G / 255d; var b = color.B / 255d;
        var max = Math.Max(r, Math.Max(g, b)); var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var hue = delta == 0 ? 0 : max == r ? 60 * (((g - b) / delta) % 6)
            : max == g ? 60 * (((b - r) / delta) + 2) : 60 * (((r - g) / delta) + 4);
        if (hue < 0) hue += 360;
        return (hue, max == 0 ? 0 : delta / max, max);
    }

    private static bool TryParseColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            var parsed = ColorConverter.ConvertFromString(value.Trim());
            if (parsed is not Color result) return false;
            color = result;
            return true;
        }
        catch { return false; }
    }

    private static bool IsValidColor(string value) =>
        (value.Length is 7 or 9) && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);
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