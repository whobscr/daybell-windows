using DayBell.Core.Theme;
namespace DayBell.Core.Tests;
public sealed class ThemePaletteTests
{
    [Fact]
    public void Create_preserves_selected_accent()
    {
        var palette = ThemePalette.Create("#465DCE", isDark: false);
        Assert.Equal("#465DCE", palette.Accent);
        Assert.Equal("#FFFFFF", palette.OnAccent);
    }
    [Fact]
    public void Create_uses_different_surfaces_for_light_and_dark_modes()
    {
        var light = ThemePalette.Create("#465DCE", isDark: false);
        var dark = ThemePalette.Create("#465DCE", isDark: true);
        Assert.NotEqual(light.Surface, dark.Surface);
        Assert.NotEqual(light.SurfaceContainer, dark.SurfaceContainer);
    }
    [Theory]
    [InlineData("blue")]
    [InlineData("#123")]
    [InlineData("#GGGGGG")]
    public void Create_rejects_invalid_hex_colors(string color) =>
        Assert.Throws<ArgumentException>(() => ThemePalette.Create(color, isDark: false));
}
