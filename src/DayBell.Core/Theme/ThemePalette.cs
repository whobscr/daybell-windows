namespace DayBell.Core.Theme;

public sealed record ThemePalette(
    string Accent,
    string AccentContainer,
    string OnAccent,
    string Surface,
    string SurfaceContainer,
    string OnSurface)
{
    public static ThemePalette Create(string accentHex, bool isDark)
    {
        var accent = ParseHex(accentHex);
        var onAccent = GetLuminance(accent) > 0.48
            ? "#171923"
            : "#FFFFFF";

        var surface = isDark ? "#171923" : "#F6F5FA";
        var surfaceContainer = isDark ? "#242633" : "#FFFFFF";
        var accentContainer = isDark
            ? Mix(accent, (34, 36, 49), 0.28)
            : Mix(accent, (255, 255, 255), 0.82);

        return new ThemePalette(
            ToHex(accent),
            ToHex(accentContainer),
            onAccent,
            surface,
            surfaceContainer,
            isDark ? "#F1F0F7" : "#20212A");
    }

    private static (byte R, byte G, byte B) ParseHex(string value)
    {
        var hex = value.TrimStart('#');
        if (hex.Length != 6 ||
            !byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) ||
            !byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) ||
            !byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            throw new ArgumentException("Accent color must be a six-digit RGB hex value.", nameof(value));
        }

        return (r, g, b);
    }

    private static double GetLuminance((byte R, byte G, byte B) color) =>
        (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255;

    private static (byte R, byte G, byte B) Mix(
        (byte R, byte G, byte B) foreground,
        (byte R, byte G, byte B) background,
        double amount)
    {
        static byte Channel(byte a, byte b, double t) =>
            (byte)Math.Clamp(Math.Round(a * (1 - t) + b * t), 0, 255);

        return (
            Channel(foreground.R, background.R, amount),
            Channel(foreground.G, background.G, amount),
            Channel(foreground.B, background.B, amount));
    }

    private static string ToHex((byte R, byte G, byte B) color) =>
        $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
