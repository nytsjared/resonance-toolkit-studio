using System.Text;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Texture;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CUE4Parse_Conversion.Textures;

/// <summary>WuWa fork: the JSON written beside every texture image. It is the texture package's
/// property JSON (the export array FModel's Save Properties writes, with the Texture2D object's PixelFormat and Properties), plus
/// "WuwaAssetPath" on the texture's object: its package path without "Client/Content/", "/Game/" or the extension
/// ("Aki/Effect/Texture/Tile/T_Tile_42002"), so a copy written beside a model says which texture it is.</summary>
public static class WuwaTextureJson
{
    public const string AssetPathKey = "WuwaAssetPath";

    /// <summary>"Client/Content/Aki/X/T" or "/Game/Aki/X/T.T" -> "Aki/X/T".</summary>
    public static string AssetPath(string packagePath)
    {
        var p = packagePath.Replace('\\', '/').TrimStart('/');
        int slash = p.LastIndexOf('/'), dot = p.LastIndexOf('.');
        if (dot > slash) p = p[..dot];
        if (p.StartsWith("Client/Content/", StringComparison.OrdinalIgnoreCase)) p = p["Client/Content/".Length..];
        else if (p.StartsWith("Game/", StringComparison.OrdinalIgnoreCase)) p = p["Game/".Length..];   // /Game/ = Client/Content/
        return p;
    }

    /// <summary>The texture's package path as the provider names it (Client/Content/Aki/...), or null.</summary>
    public static string? PackagePath(UTexture texture)
    {
        var owner = texture.Owner;
        if (owner == null) return null;
        return owner.Provider?.FixPath(owner.Name) ?? owner.Name;
    }

    /// <summary>The JSON (UTF-8, indented) for a texture: its package's exports, the texture's object tagged with the asset path.</summary>
    public static byte[] Build(UTexture texture, string? packagePath = null)
    {
        packagePath ??= PackagePath(texture) ?? texture.Name;
        UObject[] exports;
        try { exports = texture.Owner?.GetExports().ToArray() ?? [texture]; }
        catch (Exception) { exports = [texture]; }   // a package whose other exports fail to load: the texture alone
        var array = JArray.Parse(JsonConvert.SerializeObject(exports, Formatting.Indented));
        Tag(array, texture.Name, texture.ExportType, AssetPath(packagePath));
        return Encoding.UTF8.GetBytes(array.ToString(Formatting.Indented));
    }

    /// <summary>Adds WuwaAssetPath to the texture's object in a package export array (by name, else the first Texture* object).</summary>
    public static void Tag(JArray exports, string name, string? type, string assetPath)
    {
        var obj = exports.OfType<JObject>().FirstOrDefault(o => (string?)o["Name"] == name && (type == null || (string?)o["Type"] == type))
                  ?? exports.OfType<JObject>().FirstOrDefault(o => ((string?)o["Type"])?.StartsWith("Texture", StringComparison.Ordinal) == true);
        if (obj != null) obj[AssetPathKey] = assetPath;
    }
}
