namespace DayBell.Core.Theme;

public sealed record ThemePalette(
    string Accent, string AccentContainer, string OnAccent,
    string Surface, string SurfaceContainer, string OnSurface, string AccentHover, string AccentSelected,
    string Field, string FieldBorder, string HoverSurface, string Line, string ReadOnlySurface,
    string HeroSurface, string SidebarLine, string StatusSurface, string NavHover, string DropdownBorder,
    string ScrollTrack, string ScrollThumb, string ScrollThumbHover)
{
    public static ThemePalette Create(string accentHex, bool isDark)
    {
        var source = ParseHex(accentHex);
        var sourceLch = ToOklch(ToOklab(source));
        var primaryLightness = isDark ? 0.56 : Math.Clamp(sourceLch.L, 0.48, 0.68);
        var primaryChroma = isDark ? sourceLch.C * 0.50 : sourceLch.C;
        var primary = FromOklch(primaryLightness, primaryChroma, sourceLch.H);

        // Dark-mode primary buttons must retain readable white foreground text.
        if (isDark)
        {
            while (Contrast(primary, (255, 255, 255)) < 4.5 && primaryLightness > 0.42)
            {
                primaryLightness -= 0.01;
                primary = FromOklch(primaryLightness, primaryChroma, sourceLch.H);
            }
        }

        var accent = ToOklch(ToOklab(primary));
        var container = isDark
            ? FromOklch(0.295, Math.Min(accent.C * 0.24, 0.055), accent.H)
            : FromOklch(0.945, Math.Min(accent.C * 0.20, 0.045), accent.H);
        var selected = isDark
            ? FromOklch(0.355, Math.Min(accent.C * 0.30, 0.070), accent.H)
            : FromOklch(0.915, Math.Min(accent.C * 0.26, 0.060), accent.H);
        var accentHover = isDark
            ? FromOklch(Math.Min(0.79, accent.L + 0.065), accent.C * 0.78, accent.H)
            : FromOklch(Math.Max(0.40, accent.L - 0.065), accent.C, accent.H);
        var onAccent = isDark || Contrast(primary, (255, 255, 255)) >= Contrast(primary, (0, 0, 0))
            ? "#FFFFFF" : "#000000";

        // Surface colors use the selected hue, but deliberately tiny OKLCH chroma.
        // This keeps dark surfaces dark and avoids the near-black/high-saturation look.
        var hue = sourceLch.H;
        var tint = sourceLch.C;
        (byte R, byte G, byte B) Surface(double lightness, double chromaScale, double chromaCap) =>
            FromOklch(lightness, Math.Min(tint * chromaScale, chromaCap), hue);
        string Hex(double lightness, double chromaScale, double chromaCap) =>
            ToHex(Surface(lightness, chromaScale, chromaCap));

        var page = isDark ? Hex(0.175, 0.10, 0.018) : Hex(0.975, 0.07, 0.010);
        var card = isDark ? Hex(0.225, 0.12, 0.022) : Hex(0.995, 0.06, 0.008);
        var field = isDark ? Hex(0.275, 0.13, 0.024) : Hex(0.990, 0.06, 0.009);
        var hoverSurface = isDark ? Hex(0.295, 0.15, 0.026) : Hex(0.960, 0.08, 0.012);
        var line = isDark ? Hex(0.365, 0.12, 0.020) : Hex(0.880, 0.08, 0.014);
        var fieldBorder = isDark ? Hex(0.435, 0.12, 0.022) : Hex(0.790, 0.08, 0.016);
        var readOnly = isDark ? Hex(0.250, 0.12, 0.020) : Hex(0.940, 0.07, 0.011);
        var hero = isDark ? Hex(0.205, 0.13, 0.022) : Hex(0.950, 0.08, 0.012);
        var sidebarLine = isDark ? Hex(0.305, 0.10, 0.017) : Hex(0.910, 0.07, 0.012);
        var status = isDark ? Hex(0.210, 0.12, 0.020) : Hex(0.955, 0.07, 0.011);
        var navHover = isDark ? Hex(0.295, 0.15, 0.026) : Hex(0.960, 0.08, 0.012);
        var dropdownBorder = isDark ? Hex(0.435, 0.12, 0.022) : Hex(0.790, 0.08, 0.016);
        var scrollTrack = isDark ? Hex(0.285, 0.12, 0.020) : Hex(0.925, 0.07, 0.011);
        var scrollThumb = isDark ? Hex(0.570, 0.10, 0.020) : Hex(0.700, 0.07, 0.014);
        var scrollThumbHover = isDark ? Hex(0.690, 0.12, 0.022) : Hex(0.560, 0.08, 0.016);

        var onSurface = isDark ? "#F1F2F8" : "#20212A";
        return new(ToHex(primary), ToHex(container), onAccent,
            page, card, onSurface, ToHex(accentHover), ToHex(selected),
            field, fieldBorder, hoverSurface, line, readOnly,
            hero, sidebarLine, status, navHover, dropdownBorder,
            scrollTrack, scrollThumb, scrollThumbHover);
    }

    public static bool IsValidHex(string? value) =>
        value is not null && (value.Length == 6 || (value.Length == 7 && value[0] == '#')) &&
        value.TrimStart('#').Length == 6 && value.TrimStart('#').All(Uri.IsHexDigit);

    private static (byte R, byte G, byte B) ParseHex(string value)
    {
        if (!IsValidHex(value)) throw new ArgumentException("Accent color must be a six-digit RGB hex value.", nameof(value));
        var h = value.TrimStart('#');
        return (Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16));
    }
    private static double Linear(byte v)
    {
        var c = v / 255d;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }
    private static (double L, double A, double B) ToOklab((byte R, byte G, byte B) c)
    {
        var r=Linear(c.R); var g=Linear(c.G); var b=Linear(c.B);
        var l=Math.Cbrt(0.4122214708*r+0.5363325363*g+0.0514459929*b);
        var m=Math.Cbrt(0.2119034982*r+0.6806995451*g+0.1073969566*b);
        var s=Math.Cbrt(0.0883024619*r+0.2817188376*g+0.6299787005*b);
        return (0.2104542553*l+0.7936177850*m-0.0040720468*s,
            1.9779984951*l-2.4285922050*m+0.4505937099*s,
            0.0259040371*l+0.7827717662*m-0.8086757660*s);
    }
    private static (double L,double C,double H) ToOklch((double L,double A,double B) v) =>
        (v.L,Math.Sqrt(v.A*v.A+v.B*v.B),(Math.Atan2(v.B,v.A)*180/Math.PI+360)%360);
    private static (byte R,byte G,byte B) FromOklch(double l,double c,double h)
    {
        var rad=h*Math.PI/180;
        for(var i=0;i<28;i++)
        {
            var a=c*Math.Cos(rad); var b=c*Math.Sin(rad);
            var lp=l+0.3963377774*a+0.2158037573*b;
            var mp=l-0.1055613458*a-0.0638541728*b;
            var sp=l-0.0894841775*a-1.2914855480*b;
            var ll=lp*lp*lp; var mm=mp*mp*mp; var ss=sp*sp*sp;
            var r=4.0767416621*ll-3.3077115913*mm+0.2309699292*ss;
            var g=-1.2684380046*ll+2.6097574011*mm-0.3413193965*ss;
            var bl=-0.0041960863*ll-0.7034186147*mm+1.7076147010*ss;
            if(r is >=0 and <=1 && g is >=0 and <=1 && bl is >=0 and <=1)
                return ((byte)Math.Round(Srgb(r)*255),(byte)Math.Round(Srgb(g)*255),(byte)Math.Round(Srgb(bl)*255));
            c*=0.82;
        }
        return (128,128,128);
    }
    private static double Srgb(double c) => c<=0.0031308 ? 12.92*c : 1.055*Math.Pow(c,1/2.4)-0.055;
    private static double Contrast((byte R,byte G,byte B) a,(byte R,byte G,byte B) b)
    {
        static double L((byte R,byte G,byte B) c)
        {
            var r=Linear(c.R); var g=Linear(c.G); var bl=Linear(c.B);
            return 0.2126*r+0.7152*g+0.0722*bl;
        }
        var x=L(a); var y=L(b);
        return (Math.Max(x,y)+0.05)/(Math.Min(x,y)+0.05);
    }
    private static string ToHex((byte R,byte G,byte B) c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
