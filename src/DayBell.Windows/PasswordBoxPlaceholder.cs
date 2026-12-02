using System.Windows;
using System.Windows.Controls;

namespace DayBell.Windows;

public static class PasswordBoxPlaceholder
{
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached(
            "Placeholder",
            typeof(string),
            typeof(PasswordBoxPlaceholder),
            new PropertyMetadata(null, OnPlaceholderChanged));

    public static readonly DependencyProperty HasPasswordProperty =
        DependencyProperty.RegisterAttached(
            "HasPassword",
            typeof(bool),
            typeof(PasswordBoxPlaceholder),
            new PropertyMetadata(false));

    public static string? GetPlaceholder(DependencyObject element) =>
        (string?)element.GetValue(PlaceholderProperty);

    public static void SetPlaceholder(DependencyObject element, string? value) =>
        element.SetValue(PlaceholderProperty, value);

    public static bool GetHasPassword(DependencyObject element) =>
        (bool)element.GetValue(HasPasswordProperty);

    private static void OnPlaceholderChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not PasswordBox passwordBox)
            return;

        passwordBox.PasswordChanged -= PasswordBox_PasswordChanged;
        passwordBox.PasswordChanged += PasswordBox_PasswordChanged;
        UpdateHasPassword(passwordBox);
    }

    private static void PasswordBox_PasswordChanged(object sender, RoutedEventArgs args)
    {
        if (sender is PasswordBox passwordBox)
            UpdateHasPassword(passwordBox);
    }

    private static void UpdateHasPassword(PasswordBox passwordBox) =>
        passwordBox.SetValue(HasPasswordProperty, !string.IsNullOrEmpty(passwordBox.Password));
}
