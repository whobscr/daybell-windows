using DayBell.Core.Theme;

namespace DayBell.Core.Tests;

public sealed class ThemePaletteTests
{
    [Theory]
    [InlineData("#465DCE")][InlineData("#D32F45")][InlineData("#168C8C")]
    [InlineData("#397653")][InlineData("#C46A4A")][InlineData("#79518F")]
    public void Create_returns_valid_accent_roles_for_presets(string color)
    {
        var p=ThemePalette.Create(color,false);
        Assert.Equal(7,p.Accent.Length);
        Assert.Equal(7,p.AccentContainer.Length);
        Assert.Equal(7,p.AccentHover.Length);
        Assert.Equal(7,p.AccentSelected.Length);
        Assert.Contains(p.OnAccent,new[]{"#000000","#FFFFFF"});
    }

    [Theory]
    [InlineData("#465DCE")][InlineData("#D32F45")][InlineData("#168C8C")]
    [InlineData("#397653")][InlineData("#C46A4A")][InlineData("#79518F")]
    public void Dark_palette_uses_muted_accent_and_dark_containers(string color)
    {
        var light=ThemePalette.Create(color,false);
        var dark=ThemePalette.Create(color,true);
        Assert.NotEqual(light.Accent,dark.Accent);
        Assert.NotEqual(light.AccentContainer,dark.AccentContainer);
        Assert.NotEqual("#FFFFFF",dark.AccentContainer);
        Assert.NotEqual("#000000",dark.AccentContainer);
        Assert.NotEqual(dark.Accent,dark.AccentContainer);
    }

    [Fact]
    public void Surfaces_are_tinted_by_accent_but_keep_dark_mode_luminance()
    {
        var blue=ThemePalette.Create("#465DCE",true);
        var red=ThemePalette.Create("#D32F45",true);
        Assert.NotEqual(blue.Surface,red.Surface);
        Assert.NotEqual(blue.SurfaceContainer,red.SurfaceContainer);
        Assert.NotEqual(red.Surface,red.SurfaceContainer);
        Assert.NotEqual("#000000",red.Surface);
        Assert.NotEqual("#000000",red.SurfaceContainer);
        Assert.NotEqual(ThemePalette.Create("#D32F45",false).Surface,red.Surface);
        Assert.NotEqual(ThemePalette.Create("#D32F45",false).SurfaceContainer,red.SurfaceContainer);
        Assert.NotEqual(blue.OnSurface,ThemePalette.Create("#465DCE",false).OnSurface);
    }

    [Theory]
    [InlineData("#465DCE")][InlineData("#D32F45")][InlineData("#168C8C")]
    [InlineData("#397653")][InlineData("#C46A4A")][InlineData("#79518F")]
    public void Every_surface_role_returns_a_valid_hex_color(string color)
    {
        var light=ThemePalette.Create(color,false);
        var dark=ThemePalette.Create(color,true);
        foreach(var value in new[]
        {
            light.Surface,light.SurfaceContainer,light.Field,light.FieldBorder,light.HoverSurface,
            light.Line,light.ReadOnlySurface,light.HeroSurface,light.SidebarLine,light.StatusSurface,
            light.NavHover,light.DropdownBorder,light.ScrollTrack,light.ScrollThumb,light.ScrollThumbHover,
            dark.Surface,dark.SurfaceContainer,dark.Field,dark.FieldBorder,dark.HoverSurface,
            dark.Line,dark.ReadOnlySurface,dark.HeroSurface,dark.SidebarLine,dark.StatusSurface,
            dark.NavHover,dark.DropdownBorder,dark.ScrollTrack,dark.ScrollThumb,dark.ScrollThumbHover
        })
            Assert.True(ThemePalette.IsValidHex(value), $"Invalid palette color: {value}");
    }

    [Theory]
    [InlineData("#465DCE")][InlineData("#D32F45")][InlineData("#168C8C")][InlineData("#397653")]
    [InlineData("#C46A4A")][InlineData("#79518F")]
    public void On_accent_meets_wcag_aa_contrast_for_accent(string color)
    {
        static double L(string hex)
        {
            var c=hex.TrimStart('#');
            static double Ch(byte b){var v=b/255d;return v<=.04045?v/12.92:Math.Pow((v+.055)/1.055,2.4);}
            return .2126*Ch(Convert.ToByte(c[..2],16))+.7152*Ch(Convert.ToByte(c[2..4],16))+.0722*Ch(Convert.ToByte(c[4..6],16));
        }
        foreach(var dark in new[]{false,true})
        {
            var p=ThemePalette.Create(color,dark);
            var a=L(p.Accent);var b=L(p.OnAccent);
            Assert.True((Math.Max(a,b)+.05)/(Math.Min(a,b)+.05)>=4.5);
            if(dark) Assert.Equal("#FFFFFF",p.OnAccent);
        }
    }

    [Theory]
    [InlineData("blue")][InlineData("#123")][InlineData("#GGGGGG")][InlineData("#12345678")]
    public void Create_rejects_invalid_hex_colors(string color) =>
        Assert.Throws<ArgumentException>(()=>ThemePalette.Create(color,false));
}
