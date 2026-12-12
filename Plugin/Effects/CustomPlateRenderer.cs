using System;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures.TextureWraps;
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
    private const float PlateBodyAlpha = 0.98f;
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
        IFontHandle? italicFontHandle,
        float nativeHalfWidth = 0f)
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
        var geom = ComputeGeometry(center, textSize, scale, nativeHalfWidth);

        Span<Vector2> poly = stackalloc Vector2[5];
        float time = EffectClock.ElapsedMs / 1000f;

        // 1. 边缘极淡底光（避免轮廓完全发虚，真正的动态感靠下面的火焰粒子）
        BuildExpandedPolygon(geom, 3f * scale, poly);
        drawList.AddConvexPolyFilled(ref poly[0], 5, ToImColor(glowRgb, 0.06f));

        // 2. 底板：PlateStyle 决定用美术贴图还是程序化渐变。
        //    贴图 = 金属边/渐变/面板线都在图里，但配色固定；
        //    程序化 = 可以用「起始色 / 结束色」调色，但没有材质细节。
        float opacity = Math.Clamp(config.PlateOpacity, 0.2f, 1.0f);
        bool useTexture = config.PlateStyle == 0 && PlateTexture is { } tex;
        if (useTexture)
        {
            DrawPlateTexture(drawList, geom, PlateTexture!, opacity);
        }
        else
        {
            BuildExpandedPolygon(geom, 0f, poly);
            drawList.AddConvexPolyFilled(ref poly[0], 5,
                ToImColor(Vector3.Lerp(startRgb, endRgb, 0.5f), BackingAlpha * opacity));
            DrawGradientPlateBody(drawList, geom, startRgb, endRgb, PlateBodyAlpha * opacity);

            var borderCol = ToImColor(Vector3.Lerp(glowRgb, Vector3.One, 0.4f), 0.78f * opacity);
            drawList.AddPolyline(ref poly[0], 5, borderCol, ImDrawFlags.Closed, MathF.Max(1f, 1.25f * scale));
        }

        // 3. 边缘能量火焰：沿轮廓流动 + 向外向上飘散。
        //    必须画在底板之后，否则出生点会被底板盖住。
        DrawFlameEdge(drawList, geom, glowRgb, scale, time);

        // 3. 斜体名字（带 1px 深色投影，保证在紫粉底板上清晰可读）
        var textOrigin = new Vector2(center.X - textSize.X * 0.5f, center.Y - textSize.Y * 0.5f);
        var shadowOffset = new Vector2(1.2f * scale, 1.2f * scale);
        uint textCol = ToImColor(textRgb, 1.0f);
        const uint shadowCol = 0xCC12061E;

        DrawStyledText(drawList, mode, textFont, fontSize, scale, displayName, runeCount, textOrigin, shadowOffset, textCol, shadowCol);
    }

    private static PlateGeometry ComputeGeometry(Vector2 center, Vector2 textSize, float scale, float nativeHalfWidth = 0f)
    {
        float minContentW = 48f * scale;
        float padX = 14f * scale;
        float padY = 5f * scale;
        float bodyH = MathF.Max(textSize.Y + padY * 2f, 26f * scale);
        float halfH = bodyH * 0.5f;
        float leftBevel = halfH * 0.85f;
        float rightSlant = halfH * 0.85f;
        float contentW = MathF.Max(textSize.X, MathF.Max(minContentW, nativeHalfWidth * 2.1f));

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

    /// <summary>
    /// 底板美术贴图（由 Plugin 初始化时注入）。为空时回退到程序化多边形绘制。
    /// 贴图自带金属边、渐变和内发光，所以贴图模式下不再画多边形底与边框。
    /// </summary>
    public static IDalamudTextureWrap? PlateTexture { get; set; }

    private static void DrawPlateTexture(ImDrawListPtr dl, in PlateGeometry g, IDalamudTextureWrap tex, float opacity)
    {
        float w = g.XRightTop - g.XLeftTip;
        float h = g.YBot - g.YTop;
        if (w <= 1f || h <= 1f)
            return;

        var pMin = new Vector2(g.XLeftTip, g.YTop);
        var pMax = new Vector2(g.XLeftTip + w, g.YTop + h);

        dl.AddImage(tex.Handle, pMin, pMax, new Vector2(0f, 0f), new Vector2(1f, 1f), ToImColor(Vector3.One, opacity));
    }

    /// <summary>
    /// 沿底板轮廓分布的能量火焰粒子：沿边流动 → 向外法线扩散 → 向上飘散并淡出。
    /// 替代原来的静态三层发光，做出「边缘在烧」的动态感。
    /// </summary>
    private static void DrawFlameEdge(
        ImDrawListPtr drawList,
        in PlateGeometry g,
        Vector3 glowRgb,
        float scale,
        float time)
    {
        Span<Vector2> poly = stackalloc Vector2[5];
        BuildExpandedPolygon(g, 0f, poly);

        Span<float> segLen = stackalloc float[5];
        float total = 0f;
        for (int i = 0; i < 5; i++)
        {
            segLen[i] = Vector2.Distance(poly[i], poly[(i + 1) % 5]);
            total += segLen[i];
        }

        if (total <= 2f)
            return;

        int count = Math.Clamp((int)(total / (9f * MathF.Max(0.6f, scale))), 24, 120);
        var center = new Vector2((g.XLeftTip + g.XRightTop) * 0.5f, g.YMid);
        var hotRgb = new Vector3(1f, 0.86f, 1f);

        for (int i = 0; i < count; i++)
        {
            // 沿轮廓流动
            float t = Frac(time * 0.35f + i / (float)count);
            float dist = t * total;

            int seg = 0;
            float acc = 0f;
            for (int s = 0; s < 5; s++)
            {
                if (dist <= acc + segLen[s])
                {
                    seg = s;
                    break;
                }
                acc += segLen[s];
            }

            var p0 = poly[seg];
            var p1 = poly[(seg + 1) % 5];
            float local = segLen[seg] > 0.001f
                ? Math.Clamp((dist - acc) / segLen[seg], 0f, 1f)
                : 0f;
            var onEdge = Vector2.Lerp(p0, p1, local);

            var dir = p1 - p0;
            float len = dir.Length();
            if (len <= 0.001f)
                continue;

            var normal = new Vector2(dir.Y / len, -dir.X / len);
            if (Vector2.Dot(normal, onEdge - center) < 0f)
                normal = -normal;

            // 各自的生命周期：向上飘 + 淡出
            float seed = Hash01(i, 17);
            float life = Frac(time * 1.5f + seed);
            float alpha = MathF.Sin(life * MathF.PI);
            if (alpha <= 0.04f)
                continue;

            var offset = normal * ((2f + life * 7f) * scale)
                         + new Vector2(0f, -life * 11f * scale);
            var pos = onEdge + offset;

            var col = Vector3.Lerp(glowRgb, hotRgb, life * 0.7f);
            float size = (1.2f + (1f - life) * 1.6f) * scale;

            // 拖尾：往法线内侧 + 向下回退，做出火苗根部
            for (int k = 2; k >= 1; k--)
            {
                var tail = pos + normal * (-k * 1.6f * scale) + new Vector2(0f, k * 2.4f * scale);
                drawList.AddCircleFilled(tail, size * (1f - k * 0.2f),
                    ToImColor(col, alpha * (0.5f - k * 0.14f)), 6);
            }

            drawList.AddCircleFilled(pos, size, ToImColor(col, alpha), 6);
        }
    }

    private static float Frac(float v) => v - MathF.Floor(v);

    private static float Hash01(int index, int salt)
    {
        unchecked
        {
            uint x = (uint)(index * 73856093) ^ (uint)(salt * 19349663);
            x ^= x >> 13;
            x *= 0x85ebca6b;
            x ^= x >> 16;
            return (x & 0xFFFFFF) / (float)0x1000000;
        }
    }

    private static void DrawGradientPlateBody(
        ImDrawListPtr drawList,
        in PlateGeometry g,
        Vector3 startRgb,
        Vector3 endRgb,
        float alpha)
    {
        float totalSpan = MathF.Max(1f, g.XRightTop - g.XLeftTip);

        DrawGradientSegment(drawList, g, g.XLeftTip, g.XLeftShoulder, LeftBevelStrips, totalSpan, startRgb, endRgb, alpha);
        DrawGradientSegment(drawList, g, g.XLeftShoulder, g.XRightBot, BodyStrips, totalSpan, startRgb, endRgb, alpha);
        DrawGradientSegment(drawList, g, g.XRightBot, g.XRightTop, RightSlantStrips, totalSpan, startRgb, endRgb, alpha);
    }

    private static void DrawGradientSegment(
        ImDrawListPtr drawList,
        in PlateGeometry g,
        float segStart,
        float segEnd,
        int stripCount,
        float totalSpan,
        Vector3 startRgb,
        Vector3 endRgb,
        float alpha)
    {
        if (segEnd - segStart <= 0.01f || stripCount <= 0)
            return;

        for (int i = 0; i < stripCount; i++)
        {
            float x0 = segStart + (segEnd - segStart) * (i / (float)stripCount);
            float x1 = segStart + (segEnd - segStart) * ((i + 1) / (float)stripCount);

            float tMid = Math.Clamp(((x0 + x1) * 0.5f - g.XLeftTip) / totalSpan, 0f, 1f);
            uint col = ToImColor(Vector3.Lerp(startRgb, endRgb, tMid), alpha);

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
