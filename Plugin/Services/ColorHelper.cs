using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace NameplateSync.Services;

public class ColorHelper
{
    private readonly List<(ushort Id, Vector3 Rgb)> uiColors = new();

    public ColorHelper(IDataManager dataManager)
    {
        var sheet = dataManager.GetExcelSheet<UIColor>();
        if (sheet == null) return;

        foreach (var row in sheet)
        {
            // UIColor.Dark / Light 存储格式为 RRGGBBAA (大端或 RGBA)
            var rgba = row.Dark;
            if (rgba == 0) continue;

            byte r = (byte)((rgba >> 24) & 0xFF);
            byte g = (byte)((rgba >> 16) & 0xFF);
            byte b = (byte)((rgba >> 8) & 0xFF);
            uiColors.Add(((ushort)row.RowId, new Vector3(r / 255f, g / 255f, b / 255f)));
        }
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

    public ushort FindNearestUiColorId(Vector3 targetRgb)
    {
        ushort bestId = 1;
        float bestDist = float.MaxValue;

        foreach (var (id, rgb) in uiColors)
        {
            var dist = Vector3.DistanceSquared(targetRgb, rgb);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestId = id;
            }
        }

        return bestId;
    }

    /// <summary>
    /// 构造带纯色或逐字渐变色 + 描边色的 SeString
    /// </summary>
    public SeString BuildStyledName(string text, bool useGradient, string startHex, string endHex, string glowHex)
    {
        var builder = new SeStringBuilder();
        if (string.IsNullOrEmpty(text))
            return builder.Build();

        var startVec = HexToVector4(startHex);
        var endVec = HexToVector4(endHex);
        var glowVec = HexToVector4(glowHex);

        var startRgb = new Vector3(startVec.X, startVec.Y, startVec.Z);
        var endRgb = new Vector3(endVec.X, endVec.Y, endVec.Z);
        var glowId = FindNearestUiColorId(new Vector3(glowVec.X, glowVec.Y, glowVec.Z));

        builder.AddUiGlow(glowId);

        if (!useGradient || text.Length <= 1)
        {
            var colorId = FindNearestUiColorId(startRgb);
            builder.AddUiForeground(colorId);
            builder.AddText(text);
            builder.AddUiForegroundOff();
        }
        else
        {
            for (int i = 0; i < text.Length; i++)
            {
                float t = (float)i / (text.Length - 1);
                var lerpRgb = Vector3.Lerp(startRgb, endRgb, t);
                var colorId = FindNearestUiColorId(lerpRgb);
                builder.AddUiForeground(colorId);
                builder.AddText(text[i].ToString());
                builder.AddUiForegroundOff();
            }
        }

        builder.AddUiGlowOff();
        return builder.Build();
    }
}
