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
        // Only accent-dependent resources are derived. Neutral theme surfaces are deliberately preserved.
        Set("DayBellAccent",p.Accent);
        Set("DayBellAccentSoft",p.AccentContainer);
        Set("DayBellAccentHover",p.AccentHover);
        Set("DayBellAccentSelected",p.AccentSelected);
        Set("DayBellOnAccent",p.OnAccent);
        Set("DayBellHeroText",dark?"#F1F2F8":p.OnAccent);
        Set("DayBellFieldFocus",p.Accent);
        Set("DayBellHoverBorder",dark?p.AccentHover:p.AccentSelected);
        Set("DayBellPrimaryHover",p.AccentHover);
        Set("DayBellHeroAccent",p.Accent);
        Set("DayBellDropdownHover",p.AccentSelected);
        Set("DayBellNavSelected",p.AccentSelected);

        Set("DayBellBubbleText",dark?"#F1F2F8":"#20212A");
        Set("DayBellSurface",dark?"#171923":"#F6F5FA");
        Set("DayBellCard",dark?"#242735":"#FFFFFF");
        Set("DayBellText",dark?"#F1F2F8":"#20212A");
        Set("DayBellMuted",dark?"#B0B4C4":"#777987");
        Set("DayBellLine",dark?"#414657":"#DADCE6");
        Set("DayBellField",dark?"#303545":"#FFFFFF");
        Set("DayBellHoverBackground",dark?"#30364A":"#F8F9FF");
        Set("DayBellFieldBorder",dark?"#50586D":"#BFC3D0");
        Set("DayBellReadOnly",dark?"#292E3D":"#F0F1F6");
        Set("DayBellHeroSurface",dark?"#202433":"#F0EFF7");
        Set("DayBellSidebarLine",dark?"#343949":"#EAE9F0");
        Set("DayBellStatusSurface",dark?"#202433":"#F0F1F8");
        Set("DayBellNavHover",dark?"#30364A":"#F0EFF6");
        Set("DayBellNavHoverText",dark?"#E5E8FF":"#20212A");
        Set("DayBellDropdownSurface",dark?"#242735":"#FFFFFF");
        Set("DayBellDropdownText",dark?"#F1F2F8":"#20212A");
        Set("DayBellDropdownBorder",dark?"#50586D":"#BFC3D0");
        Set("DayBellScrollTrack",dark?"#303545":"#E4E6ED");
        Set("DayBellScrollThumb",dark?"#70798F":"#9298A8");
        Set("DayBellScrollThumbHover",dark?"#A8B1C7":"#606A82");
    }
    private static string Normalize(string s)=>"#"+s.TrimStart('#').ToUpperInvariant();
    private static void Set(string key,string color)
    {
        var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        Application.Current.Resources[key]=brush;
    }
}
