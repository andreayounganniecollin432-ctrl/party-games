using System;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Effects;

/// <summary>
/// 本地玩家专属「自定义铭牌」绘制器（仅绘制在 ImGui BackgroundDrawList 上，不参与云端同步）。
/// 几何形态为左端尖角、右端斜切的守望先锋风格底板，带三层外发光、横向多段渐变与斜体名称。
/// </summary>
public static class CustomPlateRenderer
{
    private const int LeftBevelStrips = 2;
    private const int BodyStrips = 8;
    private const int RightSlantStrips = 2;
    private const float PlateBodyAlpha = 0.92f;
    private const float BackingAlpha = 0.86f;

    private static readonly (float ExpandPx, float Alpha)[] GlowLayers =
    [
        (6f, 0.10f),
        (4f, 0.18f),
        (2f, 0.28f),
    ];

    private enum TextRenderMode
    {
        SystemItalic,
        StaggeredFallback,
        BasicDefault,
    }

    private readonly record struct PlateGeometry(
        float XLeftTip,
        float XLeftShoulder,
        float XRightBot,
        float XRightTop,
        float YTop,
        float YBot,
        float YMid,
        float HalfH,
        float LeftBevel,
        float RightSlant);

    /// <summary>
    /// 在指定屏幕锚点绘制自定义铭牌。
    /// </summary>
    public static unsafe void Draw(
        ImDrawListPtr drawList,
        Vector2 anchorScreenPos,
        string displayName,
        Configuration config,
        IFontHandle? italicFontHandle)
    {
        if (string.IsNullOrWhiteSpace(displayName)
            || !float.IsFinite(anchorScreenPos.X)
            || !float.IsFinite(anchorScreenPos.Y))
        {
            return;
        }

        float scale = Math.Clamp(config.PlateScale, 0.6f, 1.6f);
        var center = anchorScreenPos + new Vector2(config.PlateOffsetX, config.PlateOffsetY);

        var startHex = string.IsNullOrWhiteSpace(config.PlateStartHex) ? "#D63BFF" : config.PlateStartHex;
        var endHex = string.IsNullOrWhiteSpace(config.PlateEndHex) ? "#7B2CBF" : config.PlateEndHex;
        var glowHex = string.IsNullOrWhiteSpace(config.PlateGlowHex) ? "#FF6AF0" : config.PlateGlowHex;

        var startRgb = ColorHelper.HexToVector3(startHex);
        var endRgb = ColorHelper.HexToVector3(endHex);
        var glowRgb = ColorHelper.HexToVector3(glowHex);
        var textRgb = ResolveStaticTextColor(config.MyProfile, startRgb);

        float baseFontSize = UiBuilder.DefaultFontSizePx > 1f ? UiBuilder.DefaultFontSizePx : 17f;
        float fontSize = Math.Clamp(baseFontSize * 1.05f * scale, 10f, 40f);

        using var lockedItalic = italicFontHandle is { Available: true, LoadException: null }
            ? italicFontHandle.TryLock(out _)
            : null;

        ImFontPtr textFont = default;
        TextRenderMode mode;
        if (lockedItalic != null
            && !lockedItalic.ImFont.IsNull
            && lockedItalic.ImFont.IsLoaded()
            && CanRenderAllRunes(lockedItalic.ImFont, displayName))
        {
            textFont = lockedItalic.ImFont;
            mode = TextRenderMode.SystemItalic;
        }
        else if (!UiBuilder.DefaultFont.IsNull && UiBuilder.DefaultFont.IsLoaded())
        {
            textFont = UiBuilder.DefaultFont;
            mode = TextRenderMode.StaggeredFallback;
        }
        else
        {
            var currentFont = ImGui.GetFont();
            if (!currentFont.IsNull && currentFont.IsLoaded())
            {
                textFont = currentFont;
                mode = TextRenderMode.StaggeredFallback;
            }
            else
            {
                mode = TextRenderMode.BasicDefault;
            }
        }

        var (textSize, runeCount) = MeasureDisplayText(mode, textFont, fontSize, displayName);
        var geom = ComputeGeometry(center, textSize, scale);

        // 1. 外发光（3 层同形多边形外扩：6px / 4px / 2px，alpha 递减）
        Span<Vector2> poly = stackalloc Vector2[5];
        for (int i = 0; i < GlowLayers.Length; i++)
        {
            var (expand, alpha) = GlowLayers[i];
            BuildExpandedPolygon(geom, expand * scale, poly);
            drawList.AddConvexPolyFilled(ref poly[0], 5, ToImColor(glowRgb, alpha));
        }

        // 2. 底板（先铺底防抗锯齿接缝透底，再按 12 条横向梯形/三角分段填充起点->终点渐变）
        BuildExpandedPolygon(geom, 0f, poly);
        drawList.AddConvexPolyFilled(ref poly[0], 5, ToImColor(Vector3.Lerp(startRgb, endRgb, 0.5f), BackingAlpha));
        DrawGradientPlateBody(drawList, geom, startRgb, endRgb);

        var borderCol = ToImColor(Vector3.Lerp(glowRgb, Vector3.One, 0.4f), 0.78f);
        drawList.AddPolyline(ref poly[0], 5, borderCol, ImDrawFlags.Closed, MathF.Max(1f, 1.25f * scale));

        // 3. 斜体名字（带 1px 深色投影，保证在紫粉底板上清晰可读）
        var textOrigin = new Vector2(center.X - textSize.X * 0.5f, center.Y - textSize.Y * 0.5f);
        var shadowOffset = new Vector2(1.2f * scale, 1.2f * scale);
        uint textCol = ToImColor(textRgb, 1.0f);
        const uint shadowCol = 0xCC12061E;

        DrawStyledText(drawList, mode, textFont, fontSize, scale, displayName, runeCount, textOrigin, shadowOffset, textCol, shadowCol);
    }

    private static PlateGeometry ComputeGeometry(Vector2 center, Vector2 textSize, float scale)
    {
        float minContentW = 48f * scale;
        float padX = 14f * scale;
        float padY = 5f * scale;
        float bodyH = MathF.Max(textSize.Y + padY * 2f, 26f * scale);
        float halfH = bodyH * 0.5f;
        float leftBevel = halfH * 0.85f;
        float rightSlant = halfH * 0.85f;
        float contentW = MathF.Max(textSize.X, minContentW);

        float xLeftShoulder = center.X - contentW * 0.5f - padX * 0.65f;
        float xLeftTip = xLeftShoulder - leftBevel;
        float xRightBot = center.X + contentW * 0.5f + padX * 0.65f;
        float xRightTop = xRightBot + rightSlant;
        float yTop = center.Y - halfH;
        float yBot = center.Y + halfH;

        return new PlateGeometry(
            xLeftTip,
            xLeftShoulder,
            xRightBot,
            xRightTop,
            yTop,
            yBot,
            center.Y,
            halfH,
            leftBevel,
            rightSlant);
    }

    /// <summary>
    /// 按法线方向等距外扩五边形（左尖角 + 右斜切），保证各层外发光保持精确的尖角与斜边角度。
    /// </summary>
    private static void BuildExpandedPolygon(in PlateGeometry g, float expand, Span<Vector2> dst)
    {
        if (expand <= 0.001f)
        {
            dst[0] = new Vector2(g.XLeftTip, g.YMid);
            dst[1] = new Vector2(g.XLeftShoulder, g.YTop);
            dst[2] = new Vector2(g.XRightTop, g.YTop);
            dst[3] = new Vector2(g.XRightBot, g.YBot);
            dst[4] = new Vector2(g.XLeftShoulder, g.YBot);
            return;
        }

        float bodyH = g.HalfH * 2f;
        float leftEdgeLen = MathF.Sqrt(g.LeftBevel * g.LeftBevel + g.HalfH * g.HalfH);
        float rightEdgeLen = MathF.Sqrt(g.RightSlant * g.RightSlant + bodyH * bodyH);

        float yTop = g.YTop - expand;
        float yBot = g.YBot + expand;

        float xLeftTip = g.XLeftTip - expand * (leftEdgeLen / g.HalfH);
        float xLeftShoulder = g.XLeftShoulder - expand * ((leftEdgeLen - g.LeftBevel) / g.HalfH);
        float xRightTop = g.XRightTop + expand * ((rightEdgeLen + g.RightSlant) / bodyH);
        float xRightBot = g.XRightBot + expand * ((rightEdgeLen - g.RightSlant) / bodyH);

        dst[0] = new Vector2(xLeftTip, g.YMid);
        dst[1] = new Vector2(xLeftShoulder, yTop);
        dst[2] = new Vector2(xRightTop, yTop);
        dst[3] = new Vector2(xRightBot, yBot);
        dst[4] = new Vector2(xLeftShoulder, yBot);
    }

    private static void DrawGradientPlateBody(
        ImDrawListPtr drawList,
        in PlateGeometry g,
        Vector3 startRgb,
        Vector3 endRgb)
    {
        float totalSpan = MathF.Max(1f, g.XRightTop - g.XLeftTip);

        DrawGradientSegment(drawList, g, g.XLeftTip, g.XLeftShoulder, LeftBevelStrips, totalSpan, startRgb, endRgb);
        DrawGradientSegment(drawList, g, g.XLeftShoulder, g.XRightBot, BodyStrips, totalSpan, startRgb, endRgb);
        DrawGradientSegment(drawList, g, g.XRightBot, g.XRightTop, RightSlantStrips, totalSpan, startRgb, endRgb);
    }

    private static void DrawGradientSegment(
        ImDrawListPtr drawList,
        in PlateGeometry g,
        float segStart,
        float segEnd,
        int stripCount,
        float totalSpan,
        Vector3 startRgb,
        Vector3 endRgb)
    {
        if (segEnd - segStart <= 0.01f || stripCount <= 0)
            return;

        for (int i = 0; i < stripCount; i++)
        {
            float x0 = segStart + (segEnd - segStart) * (i / (float)stripCount);
            float x1 = segStart + (segEnd - segStart) * ((i + 1) / (float)stripCount);

            float tMid = Math.Clamp(((x0 + x1) * 0.5f - g.XLeftTip) / totalSpan, 0f, 1f);
            uint col = ToImColor(Vector3.Lerp(startRgb, endRgb, tMid), PlateBodyAlpha);

            var topLeft = new Vector2(x0, SampleTopY(g, x0));
            var topRight = new Vector2(x1, SampleTopY(g, x1));
            var botRight = new Vector2(x1, SampleBotY(g, x1));
            var botLeft = new Vector2(x0, SampleBotY(g, x0));

            if (MathF.Abs(topLeft.Y - botLeft.Y) < 0.01f)
            {
                drawList.AddTriangleFilled(topLeft, topRight, botRight, col);
            }
            else if (MathF.Abs(topRight.Y - botRight.Y) < 0.01f)
            {
                drawList.AddTriangleFilled(topLeft, topRight, botLeft, col);
            }
            else
            {
                drawList.AddQuadFilled(topLeft, topRight, botRight, botLeft, col);
            }
        }
    }

    private static float SampleTopY(in PlateGeometry g, float x)
    {
        if (x <= g.XLeftShoulder)
        {
            float t = g.LeftBevel > 0.001f ? Math.Clamp((x - g.XLeftTip) / g.LeftBevel, 0f, 1f) : 1f;
            return g.YMid + (g.YTop - g.YMid) * t;
        }
        return g.YTop;
    }

    private static float SampleBotY(in PlateGeometry g, float x)
    {
        if (x <= g.XLeftShoulder)
        {
            float t = g.LeftBevel > 0.001f ? Math.Clamp((x - g.XLeftTip) / g.LeftBevel, 0f, 1f) : 1f;
            return g.YMid + (g.YBot - g.YMid) * t;
        }
        if (x >= g.XRightBot)
        {
            float t = g.RightSlant > 0.001f ? Math.Clamp((x - g.XRightBot) / g.RightSlant, 0f, 1f) : 1f;
            return g.YBot + (g.YTop - g.YBot) * t;
        }
        return g.YBot;
    }

    private static (Vector2 Size, int RuneCount) MeasureDisplayText(
        TextRenderMode mode,
        ImFontPtr font,
        float fontSize,
        string displayName)
    {
        if (mode == TextRenderMode.SystemItalic)
        {
            var size = ImGui.CalcTextSizeA(font, fontSize, float.MaxValue, 0f, displayName, out _);
            return (size, 0);
        }

        if (mode == TextRenderMode.BasicDefault)
        {
            return (ImGui.CalcTextSize(displayName), 0);
        }

        float totalW = 0f;
        float maxH = 0f;
        int count = 0;
        Span<byte> utf8 = stackalloc byte[4];

        foreach (var rune in displayName.EnumerateRunes())
        {
            int len = rune.EncodeToUtf8(utf8);
            var runeSize = ImGui.CalcTextSizeA(font, fontSize, float.MaxValue, 0f, (ReadOnlySpan<byte>)utf8[..len], out _);
            totalW += runeSize.X;
            if (runeSize.Y > maxH)
                maxH = runeSize.Y;
            count++;
        }

        return (new Vector2(totalW, maxH), count);
    }

    private static void DrawStyledText(
        ImDrawListPtr drawList,
        TextRenderMode mode,
        ImFontPtr font,
        float fontSize,
        float scale,
        string displayName,
        int runeCount,
        Vector2 origin,
        Vector2 shadowOffset,
        uint textCol,
        uint shadowCol)
    {
        switch (mode)
        {
            case TextRenderMode.SystemItalic:
                drawList.AddText(font, fontSize, origin + shadowOffset, shadowCol, displayName);
                drawList.AddText(font, fontSize, origin, textCol, displayName);
                break;

            case TextRenderMode.StaggeredFallback:
            {
                // 逐字符垂直微错位（每字符 -0.25px * scale），整体补偿半程高度保持居中
                float baseY = origin.Y + 0.125f * scale * Math.Max(0, runeCount - 1);
                float curX = origin.X;
                int index = 0;
                Span<byte> utf8 = stackalloc byte[4];

                foreach (var rune in displayName.EnumerateRunes())
                {
                    int len = rune.EncodeToUtf8(utf8);
                    ReadOnlySpan<byte> slice = utf8[..len];
                    var charPos = new Vector2(curX, baseY - 0.25f * scale * index);

                    drawList.AddText(font, fontSize, charPos + shadowOffset, shadowCol, slice);
                    drawList.AddText(font, fontSize, charPos, textCol, slice);

                    curX += ImGui.CalcTextSizeA(font, fontSize, float.MaxValue, 0f, slice, out _).X;
                    index++;
                }
                break;
            }

            default:
                drawList.AddText(origin + shadowOffset, shadowCol, displayName);
                drawList.AddText(origin, textCol, displayName);
                break;
        }
    }

    private static unsafe bool CanRenderAllRunes(ImFontPtr font, string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (!rune.IsBmp)
                return false;
            if (font.FindGlyphNoFallback((ushort)rune.Value) == null)
                return false;
        }
        return true;
    }

    private static Vector3 ResolveStaticTextColor(NameplateProfile? profile, Vector3 fallbackRgb)
    {
        if (profile == null)
            return fallbackRgb;

        try
        {
            if (profile.EffectId < 0)
                profile.Migrate();

            var palette = PalettePresets.Resolve(profile);
            var sampled = palette.SampleAt(0.0, 0f, 0);
            if (float.IsFinite(sampled.X) && float.IsFinite(sampled.Y) && float.IsFinite(sampled.Z))
                return Vector3.Clamp(sampled, Vector3.Zero, Vector3.One);
        }
        catch
        {
            // 取色失败时退回自定义铭牌起点色
        }

        return fallbackRgb;
    }

    private static uint ToImColor(Vector3 rgb, float alpha)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.X, 0f, 1f) * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Y, 0f, 1f) * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Z, 0f, 1f) * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(alpha, 0f, 1f) * 255f), 0, 255);
        return (uint)((a << 24) | (b << 16) | (g << 8) | r);
    }
}
