using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Effects;

/// <summary>
/// 「自定义铭牌」绘制器（绘制在 ImGui BackgroundDrawList 上，随 NameplateProfile 同步生效）。
/// 支持多套美术贴图主题（横向 3-slice 自适应拉伸）与程序化渐变兜底，带边缘能量火焰与斜体名称。
/// </summary>
public static class CustomPlateRenderer
{
    public sealed record PlateThemeInfo(
        string Id,
        string Label,
        string ResourceName,
        float LeftSlicePx,
        float RightSlicePx);

    public const string DefaultThemeId = "cat-white";

    /// <summary>
    /// 内置自定义铭牌主题表（左/右固定区像素基于各贴图原始尺寸）。
    /// </summary>
    public static readonly PlateThemeInfo[] PlateThemes =
    [
        new("cat-white", "粉白猫爪", "plate-cat-white.png", 78f, 78f),
        new("purple", "紫粉霓虹", "plate-default.png", 68f, 34f),
    ];

    private static readonly ConcurrentDictionary<string, IDalamudTextureWrap> PlateTextures =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object TextureLock = new();
    private static volatile bool texturesDisposed;

    /// <summary>由 Plugin 注入的日志接口，用于在 ImGui 绘制回调内兜底记录异常与诊断信息。</summary>
    public static IPluginLog? Log { get; set; }

    private static long lastWarningLogMs = long.MinValue;
    private static long lastDiagLogMs = long.MinValue;
    private static string lastDiagSignature = string.Empty;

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
        DefaultFontWholeString,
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
    /// 全体包 try/catch，任何异常只记日志并跳过本帧，绝不向 ImGui 绘制回调泄漏。
    /// </summary>
    public static unsafe void Draw(
        ImDrawListPtr drawList,
        Vector2 anchorScreenPos,
        string displayName,
        NameplateProfile profile,
        IFontHandle? italicFontHandle,
        float nativeHalfWidth = 0f)
    {
        try
        {
            DrawCore(drawList, anchorScreenPos, displayName, profile, italicFontHandle, nativeHalfWidth);
        }
        catch (Exception ex)
        {
            long nowMs = EffectClock.ElapsedMs;
            if (nowMs - lastWarningLogMs >= 3000 || lastWarningLogMs == long.MinValue)
            {
                lastWarningLogMs = nowMs;
                Log?.Warning(ex,
                    $"[CustomPlateRenderer] 绘制自定义铭牌异常，已跳过本帧 (name='{displayName}', anchor=({anchorScreenPos.X:F1},{anchorScreenPos.Y:F1})): {ex.Message}");
            }
        }
    }

    private static unsafe void DrawCore(
        ImDrawListPtr drawList,
        Vector2 anchorScreenPos,
        string displayName,
        NameplateProfile profile,
        IFontHandle? italicFontHandle,
        float nativeHalfWidth)
    {
        if (drawList.IsNull
            || profile == null
            || string.IsNullOrWhiteSpace(displayName)
            || !float.IsFinite(anchorScreenPos.X)
            || !float.IsFinite(anchorScreenPos.Y))
        {
            return;
        }

        // 超长名字保护：避免极端长度导致顶点数/几何尺寸异常
        const int MaxDisplayRunes = 24;
        displayName = TruncateRunes(displayName, MaxDisplayRunes);
        int runeCount = CountRunes(displayName);
        if (runeCount <= 0)
            return;

        float scale = float.IsFinite(profile.PlateScale) ? Math.Clamp(profile.PlateScale, 0.6f, 1.6f) : 1.0f;
        float offsetX = float.IsFinite(profile.PlateOffsetX) ? Math.Clamp(profile.PlateOffsetX, -200f, 200f) : 0f;
        float offsetY = float.IsFinite(profile.PlateOffsetY) ? Math.Clamp(profile.PlateOffsetY, -200f, 200f) : 0f;
        var center = anchorScreenPos + new Vector2(offsetX, offsetY);
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y))
            return;

        float safeNativeHalfWidth = float.IsFinite(nativeHalfWidth)
            ? Math.Clamp(nativeHalfWidth, 0f, 400f)
            : 0f;

        var startHex = string.IsNullOrWhiteSpace(profile.PlateStartHex) ? "#D63BFF" : profile.PlateStartHex;
        var endHex = string.IsNullOrWhiteSpace(profile.PlateEndHex) ? "#7B2CBF" : profile.PlateEndHex;
        var glowHex = string.IsNullOrWhiteSpace(profile.PlateGlowHex) ? "#FF6AF0" : profile.PlateGlowHex;

        var startRgb = ColorHelper.HexToVector3(startHex);
        var endRgb = ColorHelper.HexToVector3(endHex);
        var glowRgb = ColorHelper.HexToVector3(glowHex);
        var textRgb = ResolveStaticTextColor(profile, startRgb);

        float baseFontSize = float.IsFinite(UiBuilder.DefaultFontSizePx) && UiBuilder.DefaultFontSizePx > 1f
            ? UiBuilder.DefaultFontSizePx
            : 17f;
        float fontSize = Math.Clamp(baseFontSize * 1.05f * scale, 10f, 40f);

        using var lockedItalic = italicFontHandle is { Available: true, LoadException: null }
            ? italicFontHandle.TryLock(out _)
            : null;

        // 在测量尺寸之前先通过 CanRenderAllRunes 校验字形完整性；
        // 只要目标字体缺字形（如中文/emoji），直接回退，绝不走逐字符绘制。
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
        else if (!UiBuilder.DefaultFont.IsNull
            && UiBuilder.DefaultFont.IsLoaded()
            && CanRenderAllRunes(UiBuilder.DefaultFont, displayName))
        {
            textFont = UiBuilder.DefaultFont;
            mode = TextRenderMode.DefaultFontWholeString;
        }
        else
        {
            var currentFont = ImGui.GetFont();
            if (!currentFont.IsNull
                && currentFont.IsLoaded()
                && CanRenderAllRunes(currentFont, displayName))
            {
                textFont = currentFont;
                mode = TextRenderMode.DefaultFontWholeString;
            }
            else
            {
                mode = TextRenderMode.BasicDefault;
            }
        }

        var (textSize, effectiveMode) = MeasureDisplayText(mode, textFont, fontSize, displayName, runeCount);
        mode = effectiveMode;
        if (mode == TextRenderMode.BasicDefault)
            textFont = default;

        LogDiagnosticEntry(displayName, runeCount, textSize, anchorScreenPos, fontSize, mode);

        var geom = ComputeGeometry(center, textSize, scale, fontSize, safeNativeHalfWidth);
        if (!IsValidGeometry(in geom))
            return;

        Span<Vector2> poly = stackalloc Vector2[5];
        float time = EffectClock.ElapsedMs / 1000f;

        // 底板：PlateStyle 决定用美术贴图(0)、程序化五边形渐变(1)还是纯矢量圆角胶囊(2)。
        float opacity = float.IsFinite(profile.PlateOpacity) ? Math.Clamp(profile.PlateOpacity, 0.2f, 1.0f) : 1.0f;
        int plateStyle = Math.Clamp(profile.PlateStyle, 0, 2);
        // 贴图主题要先有初值，编译器才能确认 out 变量在所有分支都被赋值
        PlateThemeInfo theme = PlateThemes[0];
        IDalamudTextureWrap? tex = null;
        bool usingVector = plateStyle == 2;
        bool usingTexture = plateStyle == 0 && TryResolvePlateTexture(profile.PlateThemeId, out theme, out tex);

        // 1. 边缘极淡底光。
        //    只在程序化五边形模式下画：贴图和矢量模式自带圆角/胶囊轮廓，
        //    五边形底光和火焰轨迹跟轮廓对不上，会露出多余棱角。
        if (!usingTexture && !usingVector)
        {
            BuildExpandedPolygon(geom, 3f * scale, poly);
            drawList.AddConvexPolyFilled(ref poly[0], 5, ToImColor(glowRgb, 0.06f));
        }

        // 2. 底板本体
        if (usingVector)
        {
            DrawVectorPlate(drawList, geom, profile, scale, opacity);
        }
        else if (usingTexture)
        {
            DrawPlateTexture(drawList, geom, tex!, theme.LeftSlicePx, theme.RightSlicePx, opacity);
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
        //    同样只在程序化五边形模式画。
        if (!usingTexture && !usingVector)
            DrawFlameEdge(drawList, geom, glowRgb, scale, time);

        // 4. 整串绘制名字（带投影，放弃逐字符 AddText 避免中文/缺字形崩溃）
        var textOrigin = new Vector2(center.X - textSize.X * 0.5f, center.Y - textSize.Y * 0.5f);
        if (!float.IsFinite(textOrigin.X) || !float.IsFinite(textOrigin.Y))
            return;

        // 非原生斜体字体时略微拉大横向阴影偏移，用整串阴影营造立体感
        var shadowOffset = mode == TextRenderMode.SystemItalic
            ? new Vector2(1.2f * scale, 1.2f * scale)
            : new Vector2(1.6f * scale, 1.2f * scale);
        uint textCol = ToImColor(textRgb, 1.0f);
        const uint shadowCol = 0xCC12061E;

        DrawStyledText(drawList, mode, textFont, fontSize, displayName, textOrigin, shadowOffset, textCol, shadowCol);
    }

    private static void LogDiagnosticEntry(
        string displayName,
        int runeCount,
        Vector2 textSize,
        Vector2 anchor,
        float fontSize,
        TextRenderMode mode)
    {
        if (Log == null)
            return;

        long nowMs = EffectClock.ElapsedMs;
        string signature = $"{displayName}|{runeCount}|{mode}|{fontSize:F1}";
        if (signature == lastDiagSignature && nowMs - lastDiagLogMs < 5000)
            return;

        lastDiagSignature = signature;
        lastDiagLogMs = nowMs;
        Log.Debug(
            $"[CustomPlateRenderer] Draw: name='{displayName}', runes={runeCount}, textSize=({textSize.X:F1},{textSize.Y:F1}), anchor=({anchor.X:F1},{anchor.Y:F1}), fontSize={fontSize:F1}, mode={mode}");
    }

    private static PlateGeometry ComputeGeometry(
        Vector2 center,
        Vector2 textSize,
        float scale,
        float fontSize,
        float nativeHalfWidth = 0f)
    {
        float safeScale = float.IsFinite(scale) ? Math.Clamp(scale, 0.6f, 1.6f) : 1.0f;
        float safeTextW = float.IsFinite(textSize.X) && textSize.X > 0f
            ? Math.Clamp(textSize.X, 1f, 1200f)
            : fontSize;
        float safeTextH = float.IsFinite(textSize.Y) && textSize.Y > 0f
            ? Math.Clamp(textSize.Y, 8f, 120f)
            : fontSize;
        float safeNativeW = float.IsFinite(nativeHalfWidth) && nativeHalfWidth > 0f
            ? Math.Clamp(nativeHalfWidth * 2.1f, 0f, 840f)
            : 0f;

        float minContentW = 48f * safeScale;
        float padX = 14f * safeScale;
        float padY = 5f * safeScale;
        float bodyH = MathF.Max(safeTextH + padY * 2f, 26f * safeScale);
        float halfH = bodyH * 0.5f;
        float leftBevel = halfH * 0.85f;
        float rightSlant = halfH * 0.85f;
        float contentW = MathF.Max(safeTextW, MathF.Max(minContentW, safeNativeW));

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

    private static bool IsValidGeometry(in PlateGeometry g)
    {
        return float.IsFinite(g.XLeftTip)
            && float.IsFinite(g.XLeftShoulder)
            && float.IsFinite(g.XRightBot)
            && float.IsFinite(g.XRightTop)
            && float.IsFinite(g.YTop)
            && float.IsFinite(g.YBot)
            && float.IsFinite(g.YMid)
            && float.IsFinite(g.HalfH)
            && g.HalfH >= 1f
            && g.XRightTop > g.XLeftTip + 1f
            && g.YBot > g.YTop + 1f;
    }

    /// <summary>
    /// 按法线方向等距外扩五边形（左尖角 + 右斜切），保证各层外发光保持精确的尖角与斜边角度。
    /// </summary>
    private static void BuildExpandedPolygon(in PlateGeometry g, float expand, Span<Vector2> dst)
    {
        float bodyH = g.HalfH * 2f;
        if (expand <= 0.001f || g.HalfH <= 0.001f || bodyH <= 0.001f)
        {
            dst[0] = new Vector2(g.XLeftTip, g.YMid);
            dst[1] = new Vector2(g.XLeftShoulder, g.YTop);
            dst[2] = new Vector2(g.XRightTop, g.YTop);
            dst[3] = new Vector2(g.XRightBot, g.YBot);
            dst[4] = new Vector2(g.XLeftShoulder, g.YBot);
            return;
        }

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

    /// <summary>重置并准备重新加载铭牌贴图缓存。</summary>
    public static void ResetPlateTextures()
    {
        lock (TextureLock)
        {
            texturesDisposed = false;
            foreach (var pair in PlateTextures)
                pair.Value.Dispose();
            PlateTextures.Clear();
        }
    }

    /// <summary>注册指定主题的美术底板贴图（由 Plugin 初始化时异步加载后注入）。</summary>
    public static void SetPlateTexture(string themeId, IDalamudTextureWrap? texture)
    {
        if (texture == null)
            return;

        lock (TextureLock)
        {
            if (texturesDisposed)
            {
                texture.Dispose();
                return;
            }

            if (PlateTextures.TryGetValue(themeId, out var existing) && !ReferenceEquals(existing, texture))
                existing.Dispose();

            PlateTextures[themeId] = texture;
        }
    }

    /// <summary>释放所有已加载的铭牌底板贴图。</summary>
    public static void DisposePlateTextures()
    {
        lock (TextureLock)
        {
            texturesDisposed = true;
            foreach (var pair in PlateTextures)
                pair.Value.Dispose();
            PlateTextures.Clear();
        }
    }

    private static bool TryResolvePlateTexture(
        string? themeId,
        out PlateThemeInfo theme,
        [NotNullWhen(true)] out IDalamudTextureWrap? tex)
    {
        theme = PlateThemes[0];
        if (!string.IsNullOrWhiteSpace(themeId))
        {
            var normalized = themeId.Trim();
            for (int i = 0; i < PlateThemes.Length; i++)
            {
                if (string.Equals(PlateThemes[i].Id, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    theme = PlateThemes[i];
                    break;
                }
            }
        }

        if (!texturesDisposed && PlateTextures.TryGetValue(theme.Id, out tex) && tex != null)
            return true;

        tex = null;
        return false;
    }

    /// <summary>
    /// 纯矢量铭牌绘制（PlateStyle = 2）：圆角胶囊主体 + 外描边 + 内描边 + 左右矢量猫爪。
    /// 全程仅使用 ImGui 矢量图元（AddRectFilled / AddRect / AddCircleFilled），任意缩放均清晰无位图糊边。
    /// </summary>
    private static void DrawVectorPlate(
        ImDrawListPtr dl,
        in PlateGeometry g,
        NameplateProfile profile,
        float scale,
        float opacity)
    {
        var pMin = new Vector2(g.XLeftTip, g.YTop);
        var pMax = new Vector2(g.XRightTop, g.YBot);
        float w = pMax.X - pMin.X;
        float h = pMax.Y - pMin.Y;
        if (!float.IsFinite(w) || !float.IsFinite(h) || w <= 2f || h <= 2f)
            return;

        float cornerRatio = float.IsFinite(profile.PlateCornerRadius)
            ? Math.Clamp(profile.PlateCornerRadius, 0f, 1f)
            : 1.0f;
        float radius = MathF.Min(w, h) * 0.5f * cornerRatio;

        float outerWidth = float.IsFinite(profile.PlateOutlineWidth)
            ? Math.Clamp(profile.PlateOutlineWidth, 1f, 6f) * scale
            : 2.0f * scale;
        float gap = float.IsFinite(profile.PlateOutlineGap)
            ? Math.Clamp(profile.PlateOutlineGap, 0f, 6f) * scale
            : 2.0f * scale;
        float innerWidth = float.IsFinite(profile.PlateInnerOutlineWidth)
            ? Math.Clamp(profile.PlateInnerOutlineWidth, 0f, 4f) * scale
            : 1.0f * scale;

        var fillHex = string.IsNullOrWhiteSpace(profile.PlateFillHex) ? "#FFFFFF" : profile.PlateFillHex;
        var outerHex = string.IsNullOrWhiteSpace(profile.PlateOutlineHex) ? "#FFB6D5" : profile.PlateOutlineHex;
        var innerHex = string.IsNullOrWhiteSpace(profile.PlateInnerOutlineHex) ? "#FF7FA8" : profile.PlateInnerOutlineHex;

        uint fillCol = ToImColor(ColorHelper.HexToVector3(fillHex), opacity);
        uint outerCol = ToImColor(ColorHelper.HexToVector3(outerHex), opacity);
        uint innerCol = ToImColor(ColorHelper.HexToVector3(innerHex), opacity);

        // 1. 主体圆角矩形填充（ImGui rounding 会自动夹紧到 min(w,h)/2，且自带 AA）
        dl.AddRectFilled(pMin, pMax, fillCol, radius, ImDrawFlags.RoundCornersAll);

        // 2. 外描边（ImGui AddRect 描边以路径为中心向内外各展 thickness/2）
        dl.AddRect(pMin, pMax, outerCol, radius, ImDrawFlags.RoundCornersAll, outerWidth);

        // 3. 内描边：向内缩 (outerWidth/2 + gap + innerWidth/2)，保证内/外描边净间距精确等于 gap
        float innerInset = outerWidth * 0.5f + gap + innerWidth * 0.5f;
        if (innerWidth > 0.05f)
        {
            var innerMin = pMin + new Vector2(innerInset, innerInset);
            var innerMax = pMax - new Vector2(innerInset, innerInset);
            if (innerMax.X > innerMin.X + 2f && innerMax.Y > innerMin.Y + 2f)
            {
                float innerRadius = MathF.Max(0f, radius - innerInset);
                dl.AddRect(innerMin, innerMax, innerCol, innerRadius, ImDrawFlags.RoundCornersAll, innerWidth);
            }
        }

        // 4. 左右猫爪装饰（位于两端圆角安全区内，纯 AddCircleFilled 组合，不使用不存在的 AddEllipseFilled）
        if (profile.PlateShowPaws)
        {
            float pawScale = float.IsFinite(profile.PlatePawScale)
                ? Math.Clamp(profile.PlatePawScale, 0.5f, 2.0f)
                : 1.0f;
            float pawSize = h * 0.24f * pawScale;
            var pawHex = string.IsNullOrWhiteSpace(profile.PlatePawHex) ? "#FF8FB8" : profile.PlatePawHex;
            uint pawCol = ToImColor(ColorHelper.HexToVector3(pawHex), opacity);

            // 放置在左右端盖中心（受总宽度限制避免挤压中间名字）
            float endCapOffset = MathF.Min(w * 0.22f, MathF.Max(h * 0.52f, innerInset + pawSize * 1.15f));
            var leftCenter = new Vector2(pMin.X + endCapOffset, g.YMid + pawSize * 0.12f);
            var rightCenter = new Vector2(pMax.X - endCapOffset, g.YMid + pawSize * 0.12f);

            if (rightCenter.X - leftCenter.X > pawSize * 2.2f)
            {
                DrawPaw(dl, leftCenter, pawSize, pawCol, -0.18f);
                DrawPaw(dl, rightCenter, pawSize, pawCol, 0.18f);
            }
        }
    }

    /// <summary>
    /// 纯矢量猫爪：由 3 个重叠圆形近似圆润掌垫 + 上方弧形排列的 4 个圆形脚趾组成。
    /// API 15 无 AddEllipseFilled，全程使用 AddCircleFilled（自带抗锯齿）。
    /// </summary>
    private static void DrawPaw(
        ImDrawListPtr dl,
        Vector2 center,
        float size,
        uint col,
        float tiltRad = 0f)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(size) || size < 1.5f)
            return;

        float cos = MathF.Cos(tiltRad);
        float sin = MathF.Sin(tiltRad);

        Vector2 RotateOffset(float dx, float dy) =>
            new(center.X + dx * cos - dy * sin, center.Y + dx * sin + dy * cos);

        // 掌垫：中央主圆 + 左右下方两个圆瓣，拼出饱满的猫掌肉垫轮廓
        dl.AddCircleFilled(RotateOffset(0f, size * 0.16f), size * 0.44f, col, 16);
        dl.AddCircleFilled(RotateOffset(-size * 0.24f, size * 0.28f), size * 0.30f, col, 14);
        dl.AddCircleFilled(RotateOffset(size * 0.24f, size * 0.28f), size * 0.30f, col, 14);

        // 4 个脚趾：沿掌垫上方弧形分布（-54°, -18°, +18°, +54°）
        ReadOnlySpan<float> toeAngles = [-0.94f, -0.32f, 0.32f, 0.94f];
        float toeOrbitX = size * 0.80f;
        float toeOrbitY = size * 0.72f;
        float toeRadius = size * 0.21f;

        for (int i = 0; i < toeAngles.Length; i++)
        {
            float a = toeAngles[i];
            float dx = MathF.Sin(a) * toeOrbitX;
            float dy = -MathF.Cos(a) * toeOrbitY;
            dl.AddCircleFilled(RotateOffset(dx, dy), toeRadius, col, 12);
        }
    }

    /// <summary>
    /// 横向 3-slice 绘制铭牌贴图：左右两端按真实纹理宽高比等比映射（保护猫爪与尖角不变形），
    /// 仅中间安全区随名字长度横向拉伸，高度方向整高映射。
    /// </summary>
    private static void DrawPlateTexture(
        ImDrawListPtr dl,
        in PlateGeometry g,
        IDalamudTextureWrap tex,
        float leftSlicePx,
        float rightSlicePx,
        float opacity)
    {
        float targetW = g.XRightTop - g.XLeftTip;
        float targetH = g.YBot - g.YTop;
        if (targetW <= 1f || targetH <= 1f)
            return;

        float texW = tex.Width;
        float texH = tex.Height;
        if (texW <= 1f || texH <= 1f)
            return;

        uint tint = ToImColor(Vector3.One, opacity);
        float yTop = g.YTop;
        float yBot = g.YBot;

        if (leftSlicePx <= 0f || rightSlicePx <= 0f || leftSlicePx + rightSlicePx >= texW)
        {
            dl.AddImage(tex.Handle, new Vector2(g.XLeftTip, yTop), new Vector2(g.XRightTop, yBot),
                new Vector2(0f, 0f), new Vector2(1f, 1f), tint);
            return;
        }

        // 用纹理真实高度换算屏幕像素缩放，使左/右封盖保持 1:1 原始宽高比
        float texScale = targetH / texH;
        float leftW = leftSlicePx * texScale;
        float rightW = rightSlicePx * texScale;

        if (leftW + rightW > targetW)
        {
            float shrink = targetW / (leftW + rightW);
            leftW *= shrink;
            rightW *= shrink;
        }

        float x0 = g.XLeftTip;
        float x1 = x0 + leftW;
        float x2 = g.XRightTop - rightW;
        float x3 = g.XRightTop;

        float u1 = Math.Clamp(leftSlicePx / texW, 0f, 1f);
        float u2 = Math.Clamp((texW - rightSlicePx) / texW, u1, 1f);

        if (x1 - x0 > 0.01f)
            dl.AddImage(tex.Handle, new Vector2(x0, yTop), new Vector2(x1, yBot), new Vector2(0f, 0f), new Vector2(u1, 1f), tint);

        if (x2 - x1 > 0.01f)
            dl.AddImage(tex.Handle, new Vector2(x1, yTop), new Vector2(x2, yBot), new Vector2(u1, 0f), new Vector2(u2, 1f), tint);

        if (x3 - x2 > 0.01f)
            dl.AddImage(tex.Handle, new Vector2(x2, yTop), new Vector2(x3, yBot), new Vector2(u2, 0f), new Vector2(1f, 1f), tint);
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

    /// <summary>
    /// 按 Rune 截断字符串（不会把 emoji 的代理对拆坏）。
    /// </summary>
    private static string TruncateRunes(string text, int maxRunes)
    {
        int count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
            if (count > maxRunes)
                break;
        }

        if (count <= maxRunes)
            return text;

        int utf16Index = 0;
        count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            count++;
            if (count > maxRunes)
                break;
            utf16Index += rune.Utf16SequenceLength;
        }

        return text[..utf16Index];
    }

    private static int CountRunes(string text)
    {
        int count = 0;
        foreach (var _ in text.EnumerateRunes())
            count++;
        return count;
    }

    private static bool IsValidTextSize(Vector2 size)
        => float.IsFinite(size.X) && float.IsFinite(size.Y) && size.X > 0.5f && size.Y > 0.5f;

    private static (Vector2 Size, TextRenderMode EffectiveMode) MeasureDisplayText(
        TextRenderMode mode,
        ImFontPtr font,
        float fontSize,
        string displayName,
        int runeCount)
    {
        if (mode is TextRenderMode.SystemItalic or TextRenderMode.DefaultFontWholeString)
        {
            if (!font.IsNull && font.IsLoaded())
            {
                var size = ImGui.CalcTextSizeA(font, fontSize, float.MaxValue, 0f, displayName, out _);
                if (IsValidTextSize(size))
                {
                    return (
                        new Vector2(Math.Clamp(size.X, 1f, 1200f), Math.Clamp(size.Y, 8f, 120f)),
                        mode);
                }
            }

            // 目标字体测出 0 或非有限值时，回退到默认字体
            mode = TextRenderMode.BasicDefault;
        }

        var defaultSize = ImGui.CalcTextSize(displayName);
        if (IsValidTextSize(defaultSize))
        {
            return (
                new Vector2(Math.Clamp(defaultSize.X, 1f, 1200f), Math.Clamp(defaultSize.Y, 8f, 120f)),
                TextRenderMode.BasicDefault);
        }

        // 极端兜底：即使默认字体也返回异常尺寸，合成有限安全尺寸防止后续几何 NaN
        float fallbackW = Math.Clamp(Math.Max(1, runeCount) * fontSize * 0.65f, fontSize, 800f);
        float fallbackH = Math.Clamp(fontSize, 10f, 60f);
        return (new Vector2(fallbackW, fallbackH), TextRenderMode.BasicDefault);
    }

    private static void DrawStyledText(
        ImDrawListPtr drawList,
        TextRenderMode mode,
        ImFontPtr font,
        float fontSize,
        string displayName,
        Vector2 origin,
        Vector2 shadowOffset,
        uint textCol,
        uint shadowCol)
    {
        if ((mode is TextRenderMode.SystemItalic or TextRenderMode.DefaultFontWholeString)
            && !font.IsNull
            && font.IsLoaded())
        {
            drawList.AddText(font, fontSize, origin + shadowOffset, shadowCol, displayName);
            drawList.AddText(font, fontSize, origin, textCol, displayName);
            return;
        }

        drawList.AddText(origin + shadowOffset, shadowCol, displayName);
        drawList.AddText(origin, textCol, displayName);
    }

    private static unsafe bool CanRenderAllRunes(ImFontPtr font, string text)
    {
        if (font.IsNull || !font.IsLoaded())
            return false;

        try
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
        catch
        {
            return false;
        }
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
