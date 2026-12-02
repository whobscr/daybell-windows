using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DayBell.Windows.Runtime;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfButton = System.Windows.Controls.Button;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfThickness = System.Windows.Thickness;
using WpfMessageBox = System.Windows.MessageBox;
using WpfMessageBoxButton = System.Windows.MessageBoxButton;
using WpfMessageBoxImage = System.Windows.MessageBoxImage;

namespace DayBell.Windows;

public sealed class AudioStreamSelectionWindow : Window
{
    private readonly List<WpfCheckBox> _choices = [];

    public IReadOnlyList<int>? SelectedStreamIndices { get; private set; }

    public AudioStreamSelectionWindow(LocalAudioStreamInspection inspection, IReadOnlyCollection<int>? previouslySelected)
    {
        Title = "Аудиодорожки записи";
        Width = 560;
        Height = Math.Min(620, 220 + inspection.Streams.Count * 76);
        MinWidth = 460;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        var textBrush = System.Windows.Application.Current.TryFindResource("DayBellText") as WpfBrush ?? WpfBrushes.Black;
        var mutedBrush = System.Windows.Application.Current.TryFindResource("DayBellMuted") as WpfBrush ?? WpfBrushes.Gray;
        Background = System.Windows.Application.Current.TryFindResource("DayBellSurface") as WpfBrush ?? WpfBrushes.White;

        var root = new DockPanel { Margin = new WpfThickness(22) };
        var heading = new StackPanel { Margin = new WpfThickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock
        {
            Text = "Выберите дорожки для распознавания",
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            Foreground = textBrush
        });
        heading.Children.Add(new TextBlock
        {
            Text = "Можно выбрать одну дорожку или объединить несколько. Исходный файл не изменяется.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new WpfThickness(0, 6, 0, 0),
            Foreground = mutedBrush
        });
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);

        var actions = new StackPanel { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = WpfHorizontalAlignment.Right, Margin = new WpfThickness(0, 14, 0, 0) };
        var cancel = new WpfButton { Content = "Отмена", Padding = new WpfThickness(14, 7, 14, 7), Margin = new WpfThickness(0, 0, 8, 0), MinWidth = 88 };
        cancel.Click += (_, _) => { DialogResult = false; };
        var confirm = new WpfButton { Content = "Продолжить", Padding = new WpfThickness(14, 7, 14, 7), MinWidth = 112, IsDefault = true };
        confirm.Click += (_, _) =>
        {
            var selected = _choices.Where(x => x.IsChecked == true)
                .Select(x => (int)x.Tag).Order().ToArray();
            if (selected.Length == 0)
            {
                WpfMessageBox.Show(this, "Выберите хотя бы одну аудиодорожку.", "Нет выбранных дорожек",
                    WpfMessageBoxButton.OK, WpfMessageBoxImage.Information);
                return;
            }
            SelectedStreamIndices = selected;
            DialogResult = true;
        };
        actions.Children.Add(cancel);
        actions.Children.Add(confirm);
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);

        var list = new StackPanel();
        foreach (var stream in inspection.Streams.OrderBy(x => x.StreamIndex))
        {
            var isSelected = previouslySelected?.Contains(stream.StreamIndex) == true
                || (previouslySelected is null && stream.StreamIndex == inspection.DefaultStreamIndex);
            var title = string.IsNullOrWhiteSpace(stream.Title) ? $"Дорожка {stream.StreamIndex + 1}" : stream.Title;
            var metadata = $"{stream.Codec} · {stream.SampleRateHz:N0} Гц · {stream.Channels} канал(а) · {stream.ChannelLayout}";
            if (!string.IsNullOrWhiteSpace(stream.Language)) metadata += $" · {stream.Language}";
            if (stream.IsDefault) metadata += " · по умолчанию";
            var check = new WpfCheckBox
            {
                Tag = stream.StreamIndex,
                IsChecked = isSelected,
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Foreground = textBrush },
                        new TextBlock { Text = metadata, FontSize = 11, Foreground = mutedBrush, Margin = new WpfThickness(0, 3, 0, 0) }
                    }
                },
                Margin = new WpfThickness(2, 8, 2, 8),
                Padding = new WpfThickness(4)
            };
            _choices.Add(check);
            list.Children.Add(check);
        }
        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }
}
