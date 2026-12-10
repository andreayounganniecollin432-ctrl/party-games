using System;
using System.Globalization;
using System.Numerics;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;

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
        byte r = (byte)Math.Clamp((int)(color.X * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)(color.Y * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)(color.Z * 255f), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static uint RgbToRgbaUInt(Vector3 rgb)
    {
        uint r = (uint)Math.Clamp((int)(rgb.X * 255f), 0, 255);
        uint g = (uint)Math.Clamp((int)(rgb.Y * 255f), 0, 255);
        uint b = (uint)Math.Clamp((int)(rgb.Z * 255f), 0, 255);
        return (r << 24) | (g << 16) | (b << 8) | 0xFFu;
    }

    private static Vector3 HsvToRgb(float h, float s, float v)
    {
        h = ((h % 1f) + 1f) % 1f;
        float c = v * s;
        float x = c * (1f - MathF.Abs((h * 6f) % 2f - 1f));
        float m = v - c;
        Vector3 rgb = (h * 6f) switch
        {
            < 1f => new Vector3(c, x, 0),
            < 2f => new Vector3(x, c, 0),
            < 3f => new Vector3(0, c, x),
            < 4f => new Vector3(0, x, c),
            < 5f => new Vector3(x, 0, c),
            _ => new Vector3(c, 0, x),
        };
        return rgb + new Vector3(m, m, m);
    }

    /// <summary>
    /// Honorific 同款：使用 Lumina 24位真彩色 PushColorRgba + PushEdgeColorRgba 渲染丝滑动态流光字体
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

        var lb = new Lumina.Text.SeStringBuilder();
        var startRgb = HexToVector3(startHex);
        var endRgb = HexToVector3(endHex);
        var baseGlowRgb = HexToVector3(glowHex);

        float timePhase = (float)((Environment.TickCount64 / 1000.0) * Math.Clamp(flowSpeed, 0.1f, 5.0f));

        if (flowMode == 2)
        {
            // 炫彩彩虹真彩色流光（文字色 + 描边发光色同时丝滑流动）
            for (int i = 0; i < text.Length; i++)
            {
                float hue = (i / (float)Math.Max(5, text.Length) - timePhase * 0.35f);
                var fgRgb = HsvToRgb(hue, 0.72f, 1.0f);
                var edgeRgb = HsvToRgb(hue + 0.08f, 0.90f, 0.45f);

                lb.PushColorRgba(RgbToRgbaUInt(fgRgb));
                lb.PushEdgeColorRgba(RgbToRgbaUInt(edgeRgb));
                lb.Append(text[i].ToString());
                lb.PopEdgeColor();
                lb.PopColor();
            }
        }
        else if (flowMode == 1)
        {
            // 双色往返真彩色流光
            for (int i = 0; i < text.Length; i++)
            {
                float pos = (i / (float)Math.Max(4, text.Length)) - timePhase * 0.45f;
                float t = 0.5f + 0.5f * MathF.Sin(pos * MathF.PI * 2f);
                var fgRgb = Vector3.Lerp(startRgb, endRgb, t);
                var edgeRgb = Vector3.Lerp(baseGlowRgb, fgRgb * 0.45f, 0.4f);

                lb.PushColorRgba(RgbToRgbaUInt(fgRgb));
                lb.PushEdgeColorRgba(RgbToRgbaUInt(edgeRgb));
                lb.Append(text[i].ToString());
                lb.PopEdgeColor();
                lb.PopColor();
            }
        }
        else if (!useGradient || text.Length <= 1)
        {
            lb.PushColorRgba(RgbToRgbaUInt(startRgb));
            lb.PushEdgeColorRgba(RgbToRgbaUInt(baseGlowRgb));
            lb.Append(text);
            lb.PopEdgeColor();
            lb.PopColor();
        }
        else
        {
            for (int i = 0; i < text.Length; i++)
            {
                float t = (float)i / (text.Length - 1);
                var fgRgb = Vector3.Lerp(startRgb, endRgb, t);

                lb.PushColorRgba(RgbToRgbaUInt(fgRgb));
                lb.PushEdgeColorRgba(RgbToRgbaUInt(baseGlowRgb));
                lb.Append(text[i].ToString());
                lb.PopEdgeColor();
                lb.PopColor();
            }
        }

        return SeString.Parse(lb.GetViewAsSpan());
    }
}
