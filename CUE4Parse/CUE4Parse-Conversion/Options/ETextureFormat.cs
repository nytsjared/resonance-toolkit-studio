// WuWa: changed in 2026 for this version. See CHANGES.md.
using System.ComponentModel;

namespace CUE4Parse_Conversion.Options;

public enum ETextureFormat
{
    [Description("PNG")]
    Png,
    [Description("JPEG")]
    Jpeg,
    [Description("TGA")]
    Tga,
    [Description("WebP")]
    Webp,
    /// <summary>Block-compressed 2D textures as .dds with the game's own data; everything else is written as PNG.</summary>
    [Description("DDS (PNG for uncompressed)")]
    Dds,
}
