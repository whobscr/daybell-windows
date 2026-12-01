using System.IO;
using System.Windows;
using System.Windows.Media;

namespace DayBell.Windows;

public static class ThemeManager
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DayBell", "appearance.mode");

    public static string LoadMode()
    {
        try { return File.Exists(SettingsPath) && File.ReadAllText(SettingsPath).Trim() == "Dark" ? "Dark" : "Light"; }
        catch { return "Light"; }
    }

    public static void SaveMode(string mode)
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(SettingsPath, mode == "Dark" ? "Dark" : "Light");
    }

    public static void Apply(string mode)
    {
        if (System.Windows.Application.Current is null) return;
        var dark = mode == "Dark";
        Set("DayBellAccent", dark ? "#8293FF" : "#465DCE");
        Set("DayBellAccentSoft", dark ? "#303958" : "#E7EAFE");
        Set("DayBellBubbleText", dark ? "#F1F2F8" : "#20212A");
        Set("DayBellSurface", dark ? "#171923" : "#F6F5FA");
        Set("DayBellCard", dark ? "#242735" : "#FFFFFF");
        Set("DayBellText", dark ? "#F1F2F8" : "#20212A");
        Set("DayBellMuted", dark ? "#B0B4C4" : "#777987");
        Set("DayBellLine", dark ? "#414657" : "#DADCE6");
        Set("DayBellField", dark ? "#303545" : "#FFFFFF");
        Set("DayBellFieldFocus", dark ? "#8293FF" : "#465DCE");
        Set("DayBellHoverBackground", dark ? "#30364A" : "#F8F9FF");
        Set("DayBellHoverBorder", dark ? "#59658E" : "#9DA9E8");
        Set("DayBellFieldBorder", dark ? "#50586D" : "#BFC3D0");
        Set("DayBellReadOnly", dark ? "#292E3D" : "#F0F1F6");
        Set("DayBellHeroSurface", dark ? "#202433" : "#F0EFF7");
        Set("DayBellSidebarLine", dark ? "#343949" : "#EAE9F0");
        Set("DayBellStatusSurface", dark ? "#202433" : "#F0F1F8");
        Set("DayBellNavHover", dark ? "#30364A" : "#F0EFF6");
        Set("DayBellNavSelected", dark ? "#30364A" : "#EEEFFE");
        Set("DayBellNavHoverText", dark ? "#E5E8FF" : "#20212A");
        Set("DayBellPrimaryHover", dark ? "#7183EB" : "#394FB9");
        Set("DayBellHeroAccent", dark ? "#252B40" : "#465DCE");
        Set("DayBellDropdownSurface", dark ? "#242735" : "#FFFFFF");
        Set("DayBellDropdownText", dark ? "#F1F2F8" : "#20212A");
        Set("DayBellDropdownHover", dark ? "#363D53" : "#E7EAFE");
        Set("DayBellDropdownBorder", dark ? "#50586D" : "#BFC3D0");
    }

    private static void Set(string key, string color)
    {
        var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        System.Windows.Application.Current.Resources[key] = brush;
    }
}
