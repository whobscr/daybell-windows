using System.Windows;

namespace DayBell.Windows;

public partial class CitationSourceWindow : Window
{
    public CitationSourceWindow(string title, string details, string content)
    {
        InitializeComponent();
        Title = string.IsNullOrWhiteSpace(title) ? "Источник" : title;
        SourceTitle.Text = Title;
        SourceDetails.Text = details;
        SourceDetails.Visibility = string.IsNullOrWhiteSpace(details) ? Visibility.Collapsed : Visibility.Visible;
        SourceContentBox.Text = content;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(SourceContentBox.Text))
            System.Windows.Clipboard.SetText(SourceContentBox.Text);
    }
}
