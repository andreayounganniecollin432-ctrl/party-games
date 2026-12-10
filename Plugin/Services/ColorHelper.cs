using System;
using System.Globalization;
using System.Numerics;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using NameplateSync.Effects;
using NameplateSync.Models;

namespace NameplateSync.Services;

public class ColorHelper
{
    public ColorHelper(IDataManager dataManager)
    {
        // 真彩色模式直接使用 Lumina PushColorRgba / PushEdgeColorRgba，不再受 UIColor 调色板限制
    }

    public static Vector4 HexToVector4(string hex, float alpha = 1f)
    {
        hex = hex.Trim().TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return new Vector4(r / 255f, g / 255f, b / 255f, alpha);
        }
        return new Vector4(1f, 1f, 1f, alpha);
    }

    public static Vector3 HexToVector3(string hex)
    {
        var v4 = HexToVector4(hex);
        return new Vector3(v4.X, v4.Y, v4.Z);
    }

    public static string Vector3ToHex(Vector3 color)
    {
        return Vector4ToHex(new Vector4(color.X, color.Y, color.Z, 1f));
    }

    public static string Vector4ToHex(Vector4 color)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(color.X, 0f, 1f) * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(color.Y, 0f, 1f) * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(color.Z, 0f, 1f) * 255f), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    /// <summary>
    /// 转换为 Lumina 小端 ABGR 格式（0xAABBGGRR），与 PaletteUtil.ToRgba 一致。
    /// </summary>
    public static uint RgbToRgbaUInt(Vector3 rgb) => PaletteUtil.ToRgba(rgb);

    /// <summary>
    /// 兼容旧签名的薄壳：转调 v2 EffectRenderer.Build。
    /// </summary>
    public SeString BuildStyledName(
        string text,
        bool useGradient,
        string startHex,
        string endHex,
        string glowHex,
        int flowMode = 0,
        float flowSpeed = 1.0f)
    {
        if (string.IsNullOrEmpty(text))
            return SeString.Empty;

        var temp = new NameplateProfile
        {
            UseGradient = useGradient,
            FlowMode = flowMode,
            FlowSpeed = flowSpeed,
            StartColorHex = startHex,
            EndColorHex = endHex,
            GlowColorHex = glowHex,
        };
        temp.Migrate();
        var palette = PalettePresets.Resolve(temp);
        return EffectRenderer.Build(text, temp, palette);
    }
}
