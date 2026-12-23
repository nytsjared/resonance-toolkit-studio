// ---- WuWa Studio: shared look values (our own code, not upstream FModel; see WUWA_INTEGRATION.md). ----
// Category colours and icons for the world asset groups, rarity colours, and the tile plate. One frozen brush per value,
// so a grid of thousands of tiles shares them.
using System.Collections.Generic;
using System.Windows.Media;

namespace FModel.Views;

public static class WuwaLook
{
    // muted, so a wall of mixed tiles keeps a rhythm without turning into a rainbow
    private static readonly Dictionary<string, Color> CategoryColors = new()
    {
        ["Props"] = Rgb(0xE0, 0x8A, 0x5A),
        ["Buildings"] = Rgb(0xE3, 0xC7, 0x8F),
        ["Water"] = Rgb(0x5F, 0xB8, 0xD6),
        ["Structure"] = Rgb(0xA0, 0xA7, 0xB4),
        ["Roads"] = Rgb(0x9C, 0x8F, 0x7E),
        ["Trees and plants"] = Rgb(0x6F, 0xB3, 0x8A),
        ["Rocks and ground"] = Rgb(0xB3, 0x9A, 0x6F),
        ["Lights and signs"] = Rgb(0xC9, 0xD8, 0x6A),
        ["Effect meshes"] = Rgb(0xA4, 0x8C, 0xE0),
        ["Effect shapes"] = Rgb(0xA4, 0x8C, 0xE0),
        ["Sky and weather"] = Rgb(0xB8, 0xC4, 0xD6),
        ["Cutscene props"] = Rgb(0xD0, 0x7A, 0x86),
        ["Convene stage"] = Rgb(0xB5, 0xC4, 0xA0),
        ["Other"] = Rgb(0x7F, 0x87, 0x94),
    };

    private static readonly Dictionary<string, SolidColorBrush> Brushes = new();
    private static readonly SolidColorBrush Neutral = Frozen(Rgb(0x7F, 0x87, 0x94));

    /// <summary>The colour of a world asset category (neutral grey for an unknown one).</summary>
    public static SolidColorBrush Category(string group)
    {
        if (group == null || !CategoryColors.TryGetValue(group, out var c)) return Neutral;
        lock (Brushes)
        {
            if (!Brushes.TryGetValue(group, out var b)) Brushes[group] = b = Frozen(c);
            return b;
        }
    }

    /// <summary>The game icon slot of a category, or null where it has none (its own drawing is used).</summary>
    public static string CategorySlot(string group) => group switch
    {
        "Trees and plants" => "scene.plants", "Rocks and ground" => "scene.rocks", "Props" => "scene.props", _ => null,
    };

    /// <summary>Our own drawing of a category.</summary>
    public static string CategoryDrawing(string group) => group switch
    {
        "Buildings" => "house", "Water" => "waves", "Structure" => "girder", "Lights and signs" => "lamp", "Roads" => "road",
        "Sky and weather" => "cloud", "Cutscene props" => "film", "Effect shapes" or "Effect meshes" or "Convene stage" => "sparkle",
        "Trees and plants" => "leaf", "Rocks and ground" => "rock", "Props" => "crate", _ => "folder",
    };

    /// <summary>Rarity colours (5 to 1 stars).</summary>
    public static SolidColorBrush Rarity(int stars) => stars switch
    {
        5 => R5, 4 => R4, 3 => R3, 2 => R2, 1 => R1, _ => null,
    };
    private static readonly SolidColorBrush R5 = Frozen(Rgb(0xE3, 0xB3, 0x41)), R4 = Frozen(Rgb(0xB4, 0x8C, 0xFF)),
        R3 = Frozen(Rgb(0x5A, 0xA2, 0xE0)), R2 = Frozen(Rgb(0x6F, 0xB3, 0x8A)), R1 = Frozen(Rgb(0x88, 0x88, 0x88));

    /// <summary>Element colours (1 ice, 2 fire, 3 thunder, 4 wind, 5 light, 6 dark), for our own marks next to the game's discs.</summary>
    public static SolidColorBrush Element(int e) => e is >= 1 and <= 6 ? Elements[e - 1] : null;
    public static string ElementName(int e) => e switch { 1 => "Glacio", 2 => "Fusion", 3 => "Electro", 4 => "Aero", 5 => "Spectro", 6 => "Havoc", _ => null };
    private static readonly SolidColorBrush[] Elements =
    {
        Frozen(Rgb(0x5F, 0xC8, 0xE6)), Frozen(Rgb(0xE8, 0x6A, 0x4A)), Frozen(Rgb(0xB5, 0x7B, 0xE6)),
        Frozen(Rgb(0x5F, 0xD6, 0xA8)), Frozen(Rgb(0xE6, 0xD3, 0x6A)), Frozen(Rgb(0xC2, 0x4A, 0x8A)),
    };

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
