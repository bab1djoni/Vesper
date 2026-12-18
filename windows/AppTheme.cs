using System.Windows;
using System.Windows.Media;

namespace Vesper;

/// <summary>
/// Тихие тёмные темы. Замороженная кисть из App.xaml заменяется один раз,
/// дальше у этой же кисти меняется цвет, и уже открытые экраны обновляются сразу.
/// </summary>
internal static class AppTheme
{
    internal const string Graphite = "graphite";
    internal const string Black = "black";
    internal const string Cool = "cool";
    internal const string Soft = "soft";
    internal const string Warm = "warm";
    internal const string Indigo = "indigo";

    internal static string Current { get; private set; } = Graphite;

    internal static string Normalize(string? id) => id switch
    {
        Black => Black,
        Cool => Cool,
        Soft => Soft,
        Warm => Warm,
        Indigo => Indigo,
        Graphite => Graphite,
        _ => Graphite,
    };

    internal static void Apply(string? id)
    {
        Current = Normalize(id);
        var palette = Colors(Current);
        Set("InkBrush", palette.Ink);
        Set("DrawerBrush", palette.Drawer);
        Set("PanelBrush", palette.Panel);
        Set("PanelDeepBrush", palette.PanelDeep);
        Set("TileBrush", palette.Tile);
        Set("MutedBrush", palette.Muted);
        Set("CaptionBrush", palette.Caption);
        Set("MilkBrush", palette.Milk);
        Set("PaperBrush", palette.Paper);
        Set("MarkedBrush", palette.Marked);
        Set("ControlBrush", palette.Control);
        Set("ControlHoverBrush", palette.ControlHover);
        Set("ControlPressedBrush", palette.ControlPressed);
        Set("IconBrush", palette.Icon);
        Set("IconHoverBrush", palette.IconHover);
        Set("IconPressedBrush", palette.IconPressed);
        Set("NavSelectedBrush", palette.NavSelected);
        Set("ChipBrush", palette.Chip);
        Set("FieldBrush", palette.Field);
        Set("LogoIceBrush", palette.LogoIce);
        Set("LogoFoldBrush", palette.LogoFold);
        Set("LogoWarmBrush", palette.LogoWarm);
        Set("LogoStarBrush", palette.LogoStar);
        Set("FocusBrush", palette.LogoIce);
        Set("FocusMutedBrush", WithAlpha(palette.LogoIce, 0x66));
        Set("AccentBrush", palette.LogoWarm);
        Set("AccentWashBrush", WithAlpha(palette.LogoWarm, 0x22));
        Set("AccentBorderBrush", WithAlpha(palette.LogoWarm, 0x80));
        Set("AccentHoverBrush", Mix(palette.LogoWarm, System.Windows.Media.Colors.White, 0.22));
        Set("AccentPressedBrush", Mix(palette.LogoWarm, palette.Ink, 0.13));
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Mix(Color from, Color to, double amount)
    {
        byte Blend(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return C(Blend(from.R, to.R), Blend(from.G, to.G), Blend(from.B, to.B));
    }

    internal sealed record Swatch(Brush Ink, Brush Panel, Brush Focus, Brush Accent);

    internal static Swatch Preview(string id)
    {
        var p = Colors(id);
        return new(new SolidColorBrush(p.Ink), new SolidColorBrush(p.Panel),
            new SolidColorBrush(p.LogoIce), new SolidColorBrush(p.LogoWarm));
    }

    internal readonly record struct WebChrome(string Ink, string Drawer, string Paper, string Muted, string Accent);

    internal static WebChrome WebColors()
    {
        var palette = Colors(Current);
        return new(Hex(palette.Ink), Hex(palette.Drawer), Hex(palette.Paper), Hex(palette.Muted), Hex(palette.LogoWarm));
    }

    private static string Hex(Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";

    private static void Set(string key, Color color)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
            return;
        // Кисти из App.xaml заморожены. До открытия окон подменяем их живыми,
        // дальше меняем цвет той же кисти, которую уже взял интерфейс.
        if (resources[key] is SolidColorBrush { IsFrozen: false } brush)
        {
            brush.Color = color;
            return;
        }
        resources[key] = new SolidColorBrush(color);
    }

    private readonly record struct Palette(
        Color Ink, Color Drawer, Color Panel, Color PanelDeep, Color Tile,
        Color Muted, Color Caption, Color Milk, Color Paper, Color Marked,
        Color Control, Color ControlHover, Color ControlPressed,
        Color Icon, Color IconHover, Color IconPressed,
        Color NavSelected, Color Chip, Color Field,
        Color LogoIce, Color LogoFold, Color LogoWarm, Color LogoStar);

    private static Palette Colors(string id) => id switch
    {
        Black => new(
            C(0x0B, 0x0C, 0x10), C(0x10, 0x12, 0x18), C(0x16, 0x18, 0x1F), C(0x07, 0x08, 0x0A), C(0x22, 0x24, 0x2C),
            C(0xB3, 0xB3, 0xB3), C(0x8A, 0x8A, 0x8A), C(0xE8, 0xE8, 0xE8), C(0xFF, 0xFF, 0xFF), C(0x2A, 0x2C, 0x34),
            C(0x22, 0x24, 0x2C), C(0x2E, 0x30, 0x38), C(0x16, 0x18, 0x1F),
            C(0x1C, 0x1E, 0x26), C(0x2A, 0x2C, 0x34), C(0x12, 0x14, 0x1A),
            C(0x2A, 0x2C, 0x34), C(0x22, 0x24, 0x2C), C(0x0B, 0x0C, 0x10),
            C(0xE8, 0xE8, 0xEC), C(0x8E, 0x90, 0x98), C(0xD4, 0xB4, 0x83), C(0xF2, 0xE6, 0xD0)),
        Indigo => new(
            C(0x12, 0x12, 0x1C), C(0x1A, 0x1A, 0x2E), C(0x22, 0x22, 0x3A), C(0x0E, 0x0E, 0x16), C(0x2E, 0x2E, 0x4A),
            C(0xC8, 0xC8, 0xDC), C(0x98, 0x98, 0xB0), C(0xE8, 0xE8, 0xF2), C(0xF6, 0xF6, 0xFC), C(0x2A, 0x2A, 0x4E),
            C(0x2E, 0x2E, 0x4A), C(0x3A, 0x3A, 0x5A), C(0x22, 0x22, 0x3A),
            C(0x26, 0x26, 0x40), C(0x34, 0x34, 0x56), C(0x1A, 0x1A, 0x2E),
            C(0x2A, 0x2A, 0x4E), C(0x2E, 0x2E, 0x4A), C(0x12, 0x12, 0x1C),
            C(0xC8, 0xC8, 0xF0), C(0x6E, 0x6E, 0xA8), C(0xBC, 0xAC, 0xFF), C(0xE4, 0xE4, 0xFC)),
        // Тёплый камень: страница — поднятая поверхность, не почти-чёрный графит.
        Warm => new(
            C(0x2B, 0x26, 0x1D), C(0x23, 0x1E, 0x17), C(0x3A, 0x34, 0x2A), C(0x1A, 0x16, 0x0F), C(0x45, 0x3E, 0x32),
            C(0xC4, 0xB8, 0xA6), C(0xBB, 0xAD, 0x98), C(0xE8, 0xE0, 0xD4), C(0xF4, 0xF1, 0xEB), C(0x5A, 0x4A, 0x36),
            C(0x45, 0x3E, 0x32), C(0x56, 0x4E, 0x40), C(0x34, 0x2E, 0x24),
            C(0x3E, 0x38, 0x2C), C(0x52, 0x4A, 0x3C), C(0x2E, 0x28, 0x20),
            C(0x5A, 0x4A, 0x36), C(0x45, 0x3E, 0x32), C(0x23, 0x1E, 0x17),
            C(0xF3, 0xD2, 0xA2), C(0xC4, 0x89, 0x4A), C(0xFF, 0xB5, 0x69), C(0xFF, 0xE3, 0xB8)),
        // Tailwind Slate: сине-серый фон, который не сливается с графитом.
        Cool => new(
            C(0x0F, 0x17, 0x2A), C(0x1E, 0x29, 0x3B), C(0x24, 0x30, 0x44), C(0x0B, 0x12, 0x20), C(0x33, 0x41, 0x55),
            C(0xCB, 0xD5, 0xE1), C(0x94, 0xA3, 0xB8), C(0xE2, 0xE8, 0xF0), C(0xF8, 0xFA, 0xFC), C(0x1E, 0x3A, 0x5F),
            C(0x33, 0x41, 0x55), C(0x3E, 0x4C, 0x63), C(0x1E, 0x29, 0x3B),
            C(0x2A, 0x3A, 0x50), C(0x3A, 0x4C, 0x66), C(0x1A, 0x28, 0x38),
            C(0x1E, 0x3A, 0x5F), C(0x33, 0x41, 0x55), C(0x0F, 0x17, 0x2A),
            C(0xC7, 0xD8, 0xF0), C(0x5B, 0x7E, 0xAA), C(0x75, 0xD5, 0xEF), C(0xE6, 0xF0, 0xFC)),
        // Светлее графита: серый Material/iOS, меньше контраста и меньше резкости.
        Soft => new(
            C(0x2C, 0x2C, 0x2E), C(0x3A, 0x3A, 0x3C), C(0x48, 0x48, 0x4A), C(0x1C, 0x1C, 0x1E), C(0x54, 0x54, 0x56),
            C(0xD1, 0xD1, 0xD6), C(0xCC, 0xCC, 0xD0), C(0xE5, 0xE5, 0xEA), C(0xF2, 0xF2, 0xF7), C(0x3A, 0x3A, 0x4A),
            C(0x54, 0x54, 0x56), C(0x63, 0x63, 0x66), C(0x3A, 0x3A, 0x3C),
            C(0x48, 0x48, 0x4A), C(0x5C, 0x5C, 0x60), C(0x2C, 0x2C, 0x2E),
            C(0x3A, 0x3A, 0x4A), C(0x54, 0x54, 0x56), C(0x1C, 0x1C, 0x1E),
            C(0xD8, 0xDC, 0xE4), C(0x8E, 0x96, 0xA6), C(0xA5, 0xE5, 0xD2), C(0xF3, 0xE6, 0xD4)),
        _ => new(
            C(0x10, 0x0F, 0x16), C(0x17, 0x15, 0x1F), C(0x20, 0x1E, 0x2A), C(0x14, 0x12, 0x1C), C(0x2B, 0x28, 0x38),
            C(0xC4, 0xBF, 0xD2), C(0xAA, 0xA4, 0xBC), C(0xE9, 0xE6, 0xF1), C(0xF9, 0xF7, 0xFF), C(0x39, 0x30, 0x4E),
            C(0x30, 0x2C, 0x3D), C(0x41, 0x3A, 0x54), C(0x26, 0x23, 0x33),
            C(0x28, 0x25, 0x33), C(0x39, 0x34, 0x49), C(0x21, 0x1E, 0x2C),
            C(0x35, 0x27, 0x39), C(0x25, 0x22, 0x30), C(0x1D, 0x1B, 0x26),
            C(0xCD, 0xBB, 0xFF), C(0x88, 0x69, 0xCD), C(0xFF, 0x94, 0x7F), C(0xFF, 0xCF, 0xB8)),
    };

    private static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
}
