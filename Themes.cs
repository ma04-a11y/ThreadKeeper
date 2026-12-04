using System.Windows;
using System.Windows.Media;

namespace ThreadKeeper;

public static class Themes
{
    public static readonly string[] Names = ["Blue", "Tan", "Dark"];

    sealed record Palette(string Bg, string Panel, string Fg, string SubFg, string Line, string Accent,
        string AccentFg, string Sel, string Input, string Good, string Warn, string Bad);

    static readonly Dictionary<string, Palette> Palettes = new()
    {
        ["Blue"] = new("#EEF2FF", "#D6DAF0", "#000000", "#4A5070", "#B7C5D9", "#34345C", "#FFFFFF", "#C2CAEC", "#FFFFFF", "#117743", "#A25B00", "#C0262D"),
        ["Tan"] = new("#FFFFEE", "#F0E0D6", "#2B1710", "#7A5040", "#D9BFB7", "#800000", "#FFFFFF", "#E9CDBE", "#FFFFFF", "#117743", "#A25B00", "#C0262D"),
        ["Dark"] = new("#1D1F21", "#25272B", "#C5C8C6", "#8B9096", "#3B3E43", "#81A2BE", "#111214", "#353A42", "#18191B", "#B5BD68", "#DE935F", "#CC6666"),
    };

    /// <summary>
    /// Scrollbar colours, matching the viewer's (Edge's own scrollbar, light or dark per theme):
    /// track, thumb/arrows, hovered, dragged.
    /// </summary>
    static readonly Dictionary<string, string[]> Scroll = new()
    {
        ["Blue"] = ["#FCFCFC", "#8B8B8B", "#787878", "#666666"],
        ["Tan"] = ["#FCFCFC", "#8B8B8B", "#787878", "#666666"],
        ["Dark"] = ["#2C2C2C", "#9F9F9F", "#B8B8B8", "#CCCCCC"],
    };

    public static string Normalize(string? name) =>
        Names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) ?? "Blue";

    public static Color BackgroundOf(string name) => Parse(Palettes[Normalize(name)].Bg);

    public static void Apply(string name)
    {
        var p = Palettes[Normalize(name)];
        var res = Application.Current.Resources;
        Set("Bg", p.Bg);
        Set("Panel", p.Panel);
        Set("Fg", p.Fg);
        Set("SubFg", p.SubFg);
        Set("Line", p.Line);
        Set("Accent", p.Accent);
        Set("AccentFg", p.AccentFg);
        Set("Sel", p.Sel);
        Set("InputBg", p.Input);
        Set("Good", p.Good);
        Set("Warn", p.Warn);
        Set("Bad", p.Bad);
        var sb = Scroll[Normalize(name)];
        Set("SbTrack", sb[0]);
        Set("SbThumb", sb[1]);
        Set("SbThumbHover", sb[2]);
        Set("SbThumbPressed", sb[3]);

        void Set(string key, string hex)
        {
            var b = new SolidColorBrush(Parse(hex));
            b.Freeze();
            res[key] = b;
        }
    }

    static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
