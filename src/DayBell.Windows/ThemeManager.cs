using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using DayBell.Core.Theme;
using Application = System.Windows.Application;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace DayBell.Windows;

public sealed record AppearanceSettings(string Mode, string Accent);

public static class ThemeManager
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "appearance.mode");
    private const string DefaultAccent = "#465DCE";
    private static AppearanceSettings _settings = new("Light", DefaultAccent);

    public static string LoadMode() => LoadSettings().Mode;
    public static string LoadAccent() => LoadSettings().Accent;

    public static AppearanceSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return _settings;
            var content=File.ReadAllText(SettingsPath).Trim();
            if(content.StartsWith("{",StringComparison.Ordinal))
            {
                var parsed=JsonSerializer.Deserialize<AppearanceSettings>(content);
                if(parsed is not null) _settings=new(parsed.Mode=="Dark"?"Dark":"Light",
                    ThemePalette.IsValidHex(parsed.Accent)?Normalize(parsed.Accent):DefaultAccent);
            }
            else _settings=new(content=="Dark"?"Dark":"Light",DefaultAccent);
        }
        catch { _settings=new("Light",DefaultAccent); }
        return _settings;
    }

    public static void SaveMode(string mode) => SaveSettings(mode,LoadAccent());
    public static void SaveAccent(string accent) => SaveSettings(LoadMode(),accent);
    public static void SaveSettings(string mode,string accent)
    {
        _settings=new(mode=="Dark"?"Dark":"Light",ThemePalette.IsValidHex(accent)?Normalize(accent):DefaultAccent);
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temp=SettingsPath+".tmp";
        File.WriteAllText(temp,JsonSerializer.Serialize(_settings));
        File.Move(temp,SettingsPath,overwrite:true);
    }

    public static void Apply(string mode) => Apply(mode,LoadAccent());
    public static void Apply(string mode,string accent)
    {
        if(Application.Current is null)return;
        var dark=mode=="Dark";
        var p=ThemePalette.Create(accent,dark);
        // All color surfaces are derived from the chosen accent hue. Neutral roles
        // stay low-chroma; dark mode uses low OKLCH lightness rather than blackening
        // the accent itself.
        Set("DayBellAccent",p.Accent);
        Set("DayBellAccentSoft",p.AccentContainer);
        Set("DayBellAccentHover",p.AccentHover);
        Set("DayBellAccentSelected",p.AccentSelected);
        Set("DayBellOnAccent",p.OnAccent);
        Set("DayBellHeroText",p.OnSurface);
        Set("DayBellFieldFocus",p.Accent);
        Set("DayBellHoverBorder",p.AccentHover);
        Set("DayBellPrimaryHover",p.AccentHover);
        Set("DayBellHeroAccent",p.Accent);
        Set("DayBellDropdownHover",p.AccentSelected);
        Set("DayBellNavSelected",p.AccentSelected);

        Set("DayBellBubbleText",p.OnSurface);
        Set("DayBellSurface",p.Surface);
        Set("DayBellCard",p.SurfaceContainer);
        Set("DayBellText",p.OnSurface);
        Set("DayBellMuted",dark?"#B0B4C4":"#777987");
        Set("DayBellLine",p.Line);
        Set("DayBellField",p.Field);
        Set("DayBellHoverBackground",p.HoverSurface);
        Set("DayBellFieldBorder",p.FieldBorder);
        Set("DayBellReadOnly",p.ReadOnlySurface);
        Set("DayBellHeroSurface",p.HeroSurface);
        Set("DayBellSidebarLine",p.SidebarLine);
        Set("DayBellStatusSurface",p.StatusSurface);
        Set("DayBellNavHover",p.NavHover);
        Set("DayBellNavHoverText",p.OnSurface);
        Set("DayBellDropdownSurface",p.SurfaceContainer);
        Set("DayBellDropdownText",p.OnSurface);
        Set("DayBellDropdownBorder",p.DropdownBorder);
        Set("DayBellScrollTrack",p.ScrollTrack);
        Set("DayBellScrollThumb",p.ScrollThumb);
        Set("DayBellScrollThumbHover",p.ScrollThumbHover);
    }
    private static string Normalize(string s)=>"#"+s.TrimStart('#').ToUpperInvariant();
    private static void Set(string key,string color)
    {
        var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        Application.Current.Resources[key]=brush;
    }
}
