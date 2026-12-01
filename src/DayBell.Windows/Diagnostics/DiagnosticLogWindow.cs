using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WpfButton = System.Windows.Controls.Button;

namespace DayBell.Windows.Diagnostics;

public sealed class DiagnosticLogWindow : Window
{
    private readonly System.Windows.Controls.TextBox _content = new()
    {
        IsReadOnly = true, AcceptsReturn = true, AcceptsTab = true,
        TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 12,
        Padding = new Thickness(10),
        BorderThickness = new Thickness(1),
        
    };

    public DiagnosticLogWindow()
    {
        Title = "Диагностические логи DayBell";
        SetResourceReference(BackgroundProperty, "DayBellSurface");
        SetResourceReference(ForegroundProperty, "DayBellText");
        Width = 900; Height = 620; MinWidth = 560; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(12) };
        root.SetResourceReference(System.Windows.Controls.Panel.BackgroundProperty, "DayBellSurface");
        _content.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "DayBellReadOnly");
        _content.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "DayBellText");
        _content.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "DayBellLine");
        _content.SetResourceReference(System.Windows.Controls.TextBox.CaretBrushProperty, "DayBellAccent");
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var refresh = new WpfButton { Content = "Обновить", Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(14, 6, 14, 6) };
        refresh.Click += (_, _) => LoadLogs();
        var copy = new WpfButton { Content = "Копировать всё", Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(14, 6, 14, 6) };
        copy.Click += (_, _) => System.Windows.Clipboard.SetText(_content.Text);
        var open = new WpfButton { Content = "Открыть файл", Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(14, 6, 14, 6) };
        open.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(DiagnosticLog.FileName) { UseShellExecute = true });
        buttons.Children.Add(refresh); buttons.Children.Add(copy); buttons.Children.Add(open);
        DockPanel.SetDock(buttons, Dock.Top); root.Children.Add(buttons); root.Children.Add(_content);
        Content = root;
        LoadLogs();
    }

    private void LoadLogs()
    {
        _content.Text = DiagnosticLog.ReadAll();
        _content.ScrollToEnd();
    }
}
