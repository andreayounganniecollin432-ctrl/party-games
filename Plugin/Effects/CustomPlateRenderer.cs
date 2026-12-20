using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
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

    public sealed record VectorStyleInfo(
        string Id,
        string Label);

    public const string DefaultThemeId = "cat-white";
    public const string DefaultVectorStyleId = "capsule";

    /// <summary>
    /// 10 款纯矢量铭牌样式表（与 ConfigWindow 缩略图网格共用）。
    /// </summary>
    public static readonly VectorStyleInfo[] VectorStyles =
    [
        new("capsule", "圆润胶囊"),
        new("cat-ear", "猫耳胶囊"),
        new("heart", "双心胶囊"),
        new("star", "星光胶囊"),
        new("cloud", "软萌云朵"),
        new("bubble", "泡泡点缀"),
        new("bow", "蝴蝶结"),
        new("paw", "猫爪胶囊"),
        new("petal", "花瓣蕾丝"),
        new("diamond", "切角菱框"),
    ];

    /// <summary>校验并规范化矢量样式 ID，未知值回退到 "capsule"。</summary>
    public static string NormalizeVectorStyleId(string? styleId)
    {
        if (!string.IsNullOrWhiteSpace(styleId))
        {
            var trimmed = styleId.Trim();
            for (int i = 0; i < VectorStyles.Length; i++)
            {
                if (string.Equals(VectorStyles[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
                    return VectorStyles[i].Id;
            }
        }
        return DefaultVectorStyleId;
    }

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

    private const int StackAllocColorLimit = 32;
    private const int MaxStaticColorCacheEntries = 64;

    private readonly record struct PlateColorCacheKey(
        int RuneCount,
        int EffectId,
        ulong PaletteHash,
        int FillMode,
        string FillColorHex,
        bool EdgeEnabled,
        int EdgeMode,
        string EdgeColorHex,
        int EdgeIntensityBucket,
        int SpeedBucket);

    private static readonly Dictionary<PlateColorCacheKey, (uint[] Fill, uint[] Edge)> StaticColorCache = new();
    private static readonly Dictionary<(PlateColorCacheKey Key, long Frame), (uint[] Fill, uint[] Edge)> AnimatedColorCache = new();
    private static long lastAnimatedColorFrame = -1;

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
        SelectedFontPerChar,
        MixedFontPerChar,
        DefaultFontPerChar,
        BasicDefaultWholeString,
    }

    private enum RuneFontSlot : byte
    {
        Skip = 0,
        Selected = 1,
        Fallback = 2,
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
        IFontHandle? plateFontHandle,
        float nativeHalfWidth = 0f,
        bool isInherentlyItalic = true)
    {
        try
        {
            DrawCore(
                drawList,
                anchorScreenPos,
                displayName,
                profile,
                plateFontHandle,
                nativeHalfWidth,
                isInherentlyItalic);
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
        IFontHandle? plateFontHandle,
        float nativeHalfWidth,
        bool isInherentlyItalic)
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

        if (profile.EffectId < 0)
            profile.Migrate();

        float scale = float.IsFinite(profile.PlateScale) ? Math.Clamp(profile.PlateScale, 0.6f, 1.6f) : 1.0f;
        float fontScale = float.IsFinite(profile.PlateFontScale) ? Math.Clamp(profile.PlateFontScale, 0.7f, 1.6f) : 1.0f;
        float letterSpacing = float.IsFinite(profile.PlateLetterSpacing)
            ? Math.Clamp(profile.PlateLetterSpacing, -2f, 8f) * scale
            : 0f;
        int outlinePx = Math.Clamp(profile.PlateTextOutlineWidth, 1, 3);
        float outlineOffset = outlinePx * scale;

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

        float baseFontSize = float.IsFinite(UiBuilder.DefaultFontSizePx) && UiBuilder.DefaultFontSizePx > 1f
            ? UiBuilder.DefaultFontSizePx
            : 17f;
        float fontSize = Math.Clamp(baseFontSize * 1.05f * scale * fontScale, 10f, 64f);

        using var lockedFont = plateFontHandle is { Available: true, LoadException: null }
            ? plateFontHandle.TryLock(out _)
            : null;

        // 解析选中字体与回退字体（UiBuilder.DefaultFont 含完整中文字形，缺省再看 ImGui.GetFont()）。
        // 不再整串一刀切回退，改为逐字符判定字形归属，支持中英混排混合渲染。
        ImFontPtr selectedFont = (lockedFont != null && !lockedFont.ImFont.IsNull && lockedFont.ImFont.IsLoaded())
            ? lockedFont.ImFont
            : default;

        ImFontPtr fallbackFont = default;
        if (!UiBuilder.DefaultFont.IsNull && UiBuilder.DefaultFont.IsLoaded())
        {
            fallbackFont = UiBuilder.DefaultFont;
        }
        else
        {
            var currentFont = ImGui.GetFont();
            if (!currentFont.IsNull && currentFont.IsLoaded())
                fallbackFont = currentFont;
        }

        // 逐字符判定字体归属 + 测量步进宽（测量与绘制共享同一份 runeFontSlots 与 runeAdvances，保证完全一致）
        Span<RuneFontSlot> runeFontSlots = stackalloc RuneFontSlot[runeCount];
        Span<float> runeAdvances = stackalloc float[runeCount];
        var (textSize, mode) = MeasureDisplayText(
            selectedFont,
            fallbackFont,
            fontSize,
            letterSpacing,
            displayName,
            runeCount,
            runeFontSlots,
            runeAdvances);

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

        // 4. 逐字符炫彩文字（复用 EffectRenderer.ComputePlateColors + 4 方向描边）
        var textOrigin = new Vector2(center.X - textSize.X * 0.5f, center.Y - textSize.Y * 0.5f);
        if (!float.IsFinite(textOrigin.X) || !float.IsFinite(textOrigin.Y))
            return;

        var palette = PalettePresets.Resolve(profile);
        var (fillColors, edgeColors) = GetOrComputePlateColors(profile, runeCount, palette);

        // 内置斜体字体全部命中时本身已是斜体；非斜体/混合/回退字体在开启 PlateFontItalic 时使用轻微错位模拟斜体感
        bool simulateItalic = profile.PlateFontItalic
            && !(mode == TextRenderMode.SelectedFontPerChar && isInherentlyItalic);

        DrawStyledText(
            drawList,
            mode,
            selectedFont,
            fallbackFont,
            fontSize,
            scale,
            letterSpacing,
            outlineOffset,
            profile.EdgeEnabled,
            simulateItalic,
            displayName,
            runeCount,
            runeFontSlots,
            runeAdvances,
            textOrigin,
            fillColors,
            edgeColors);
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
    /// 供 ConfigWindow 5×2 图形预览选择器调用的矢量缩略图绘制入口。
    /// 直接复用与游戏内铭牌完全一致的 DrawVectorPlateCore 几何函数，白底粉边呈现清晰缩略图。
    /// </summary>
    public static void DrawVectorStyleThumbnail(
        ImDrawListPtr dl,
        Vector2 pMin,
        Vector2 pMax,
        string styleId)
    {
        if (dl.IsNull)
            return;

        float w = pMax.X - pMin.X;
        float h = pMax.Y - pMin.Y;
        if (!float.IsFinite(w) || !float.IsFinite(h) || w <= 4f || h <= 4f)
            return;

        float thumbScale = Math.Clamp(h / 30f, 0.45f, 1.0f);
        DrawVectorPlateCore(
            dl,
            pMin,
            pMax,
            NormalizeVectorStyleId(styleId),
            cornerRatio: 1.0f,
            outerWidth: MathF.Max(1.2f, 2.0f * thumbScale),
            gap: MathF.Max(1.0f, 1.8f * thumbScale),
            innerWidth: MathF.Max(0.8f, 1.0f * thumbScale),
            fillCol: ToImColor(Vector3.One, 1.0f),
            outerCol: ToImColor(ColorHelper.HexToVector3("#FFB6D5"), 1.0f),
            innerCol: ToImColor(ColorHelper.HexToVector3("#FF7FA8"), 1.0f),
            accentCol: ToImColor(ColorHelper.HexToVector3("#FF8FB8"), 1.0f),
            showPawsOnCapsule: false,
            decorScale: 1.0f);
    }

    /// <summary>
    /// 纯矢量铭牌绘制（PlateStyle = 2）：按 PlateVectorStyleId 分派 10 种简约可爱纯几何样式。
    /// 全程仅使用 ImGui 矢量图元（AddRectFilled / AddRect / AddCircleFilled / AddTriangleFilled / AddConvexPolyFilled / AddPolyline），
    /// 任意缩放均清晰无位图糊边。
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
        var accentHex = string.IsNullOrWhiteSpace(profile.PlatePawHex) ? "#FF8FB8" : profile.PlatePawHex;

        uint fillCol = ToImColor(ColorHelper.HexToVector3(fillHex), opacity);
        uint outerCol = ToImColor(ColorHelper.HexToVector3(outerHex), opacity);
        uint innerCol = ToImColor(ColorHelper.HexToVector3(innerHex), opacity);
        uint accentCol = ToImColor(ColorHelper.HexToVector3(accentHex), opacity);

        float decorScale = float.IsFinite(profile.PlatePawScale)
            ? Math.Clamp(profile.PlatePawScale, 0.5f, 2.0f)
            : 1.0f;

        string styleId = NormalizeVectorStyleId(profile.PlateVectorStyleId);
        DrawVectorPlateCore(
            dl,
            pMin,
            pMax,
            styleId,
            cornerRatio,
            outerWidth,
            gap,
            innerWidth,
            fillCol,
            outerCol,
            innerCol,
            accentCol,
            profile.PlateShowPaws,
            decorScale);
    }

    private static void DrawVectorPlateCore(
        ImDrawListPtr dl,
        Vector2 pMin,
        Vector2 pMax,
        string styleId,
        float cornerRatio,
        float outerWidth,
        float gap,
        float innerWidth,
        uint fillCol,
        uint outerCol,
        uint innerCol,
        uint accentCol,
        bool showPawsOnCapsule,
        float decorScale)
    {
        float w = pMax.X - pMin.X;
        float h = pMax.Y - pMin.Y;
        if (!float.IsFinite(w) || !float.IsFinite(h) || w <= 2f || h <= 2f)
            return;

        float radius = MathF.Min(w, h) * 0.5f * Math.Clamp(cornerRatio, 0f, 1f);
        float innerInset = outerWidth * 0.5f + gap + innerWidth * 0.5f;
        float midY = (pMin.Y + pMax.Y) * 0.5f;
        float midX = (pMin.X + pMax.X) * 0.5f;

        switch (styleId)
        {
            case "diamond":
                DrawOctagonDiamondPlate(dl, pMin, pMax, cornerRatio, outerWidth, innerInset, innerWidth, fillCol, outerCol, innerCol, accentCol, decorScale);
                return;

            case "cloud":
                DrawScallopedEdgePlate(dl, pMin, pMax, radius, outerWidth, innerInset, innerWidth, fillCol, outerCol, innerCol, isCloud: true);
                return;

            case "petal":
                DrawScallopedEdgePlate(dl, pMin, pMax, radius, outerWidth, innerInset, innerWidth, fillCol, outerCol, innerCol, isCloud: false);
                return;
        }

        // 先画顶部外突装饰（cat-ear / bow）的底层外框，再画胶囊主体，层次自然无接缝
        if (styleId == "cat-ear")
            DrawCatEars(dl, pMin, pMax, h, outerWidth, fillCol, outerCol, accentCol, decorScale);

        // 1. 胶囊主体填充 + 外描边 + 内描边
        DrawCapsuleBase(dl, pMin, pMax, radius, outerWidth, innerInset, innerWidth, fillCol, outerCol, innerCol);

        // 2. 样式专属前景装饰（均按高度 h 等比缩放，位置受 w 夹紧避免窄名塌缩或跑出底板）
        float decorSize = h * 0.24f * decorScale;
        float endCapOffset = MathF.Min(w * 0.22f, MathF.Max(h * 0.50f, innerInset + decorSize * 1.15f));
        float leftX = pMin.X + endCapOffset;
        float rightX = pMax.X - endCapOffset;
        bool hasRoomForSideDecor = rightX - leftX > decorSize * 2.2f;

        switch (styleId)
        {
            case "heart":
                if (hasRoomForSideDecor)
                {
                    DrawHeart(dl, new Vector2(leftX, midY), decorSize * 0.95f, accentCol);
                    DrawHeart(dl, new Vector2(rightX, midY), decorSize * 0.95f, accentCol);
                }
                break;

            case "star":
                if (hasRoomForSideDecor)
                {
                    DrawStar(dl, new Vector2(leftX, midY), decorSize * 1.05f, accentCol);
                    DrawStar(dl, new Vector2(rightX, midY), decorSize * 1.05f, accentCol);
                }
                break;

            case "bubble":
                if (hasRoomForSideDecor)
                {
                    DrawBubbleCluster(dl, new Vector2(leftX, midY), decorSize, accentCol, fillCol, flipX: false);
                    DrawBubbleCluster(dl, new Vector2(rightX, midY), decorSize, accentCol, fillCol, flipX: true);
                }
                break;

            case "bow":
                DrawBow(dl, new Vector2(midX, pMin.Y + outerWidth * 0.2f), h * 0.26f * decorScale, accentCol, outerCol, fillCol);
                break;

            case "paw":
                if (hasRoomForSideDecor)
                {
                    DrawPaw(dl, new Vector2(leftX, midY + decorSize * 0.12f), decorSize, accentCol, -0.18f);
                    DrawPaw(dl, new Vector2(rightX, midY + decorSize * 0.12f), decorSize, accentCol, 0.18f);
                }
                break;

            case "capsule":
            default:
                if (showPawsOnCapsule && hasRoomForSideDecor)
                {
                    DrawPaw(dl, new Vector2(leftX, midY + decorSize * 0.12f), decorSize, accentCol, -0.18f);
                    DrawPaw(dl, new Vector2(rightX, midY + decorSize * 0.12f), decorSize, accentCol, 0.18f);
                }
                break;
        }
    }

    private static void DrawCapsuleBase(
        ImDrawListPtr dl,
        Vector2 pMin,
        Vector2 pMax,
        float radius,
        float outerWidth,
        float innerInset,
        float innerWidth,
        uint fillCol,
        uint outerCol,
        uint innerCol)
    {
        dl.AddRectFilled(pMin, pMax, fillCol, radius, ImDrawFlags.RoundCornersAll);
        dl.AddRect(pMin, pMax, outerCol, radius, ImDrawFlags.RoundCornersAll, outerWidth);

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
    }

    /// <summary>
    /// 样式 2（cat-ear）：顶部左右两只对称猫耳（外轮廓凸三角 + 填充三角 + 内部粉色小耳窝）。
    /// </summary>
    private static void DrawCatEars(
        ImDrawListPtr dl,
        Vector2 pMin,
        Vector2 pMax,
        float h,
        float outerWidth,
        uint fillCol,
        uint outerCol,
        uint accentCol,
        float decorScale)
    {
        float w = pMax.X - pMin.X;
        float earW = MathF.Min(w * 0.22f, h * 0.36f * Math.Clamp(decorScale, 0.7f, 1.35f));
        float earH = h * 0.32f * Math.Clamp(decorScale, 0.7f, 1.35f);
        if (earW < 3f || earH < 2.5f)
            return;

        float midX = (pMin.X + pMax.X) * 0.5f;
        float baseY = pMin.Y + MathF.Min(h * 0.16f, outerWidth + 2f);
        float maxOffsetFromEdge = MathF.Max(earW * 0.75f, h * 0.42f);
        float leftCenterX = MathF.Min(midX - earW * 0.65f, pMin.X + maxOffsetFromEdge);
        float rightCenterX = MathF.Max(midX + earW * 0.65f, pMax.X - maxOffsetFromEdge);

        DrawSingleCatEar(dl, leftCenterX, baseY, earW, earH, -0.14f, outerWidth, fillCol, outerCol, accentCol);
        DrawSingleCatEar(dl, rightCenterX, baseY, earW, earH, 0.14f, outerWidth, fillCol, outerCol, accentCol);
    }

    private static void DrawSingleCatEar(
        ImDrawListPtr dl,
        float cx,
        float baseY,
        float earW,
        float earH,
        float lean,
        float outerWidth,
        uint fillCol,
        uint outerCol,
        uint accentCol)
    {
        var pLeft = new Vector2(cx - earW * 0.5f, baseY);
        var pRight = new Vector2(cx + earW * 0.5f, baseY);
        var pTip = new Vector2(cx + earW * lean, baseY - earH);

        dl.AddTriangleFilled(pLeft, pTip, pRight, fillCol);
        dl.AddTriangle(pLeft, pTip, pRight, outerCol, MathF.Max(1f, outerWidth));

        // 内部粉嫩耳窝（向中心收缩）
        float inset = MathF.Max(1.2f, outerWidth * 0.85f);
        if (earW > inset * 3f && earH > inset * 2.4f)
        {
            var iLeft = new Vector2(cx - earW * 0.28f, baseY - inset * 0.25f);
            var iRight = new Vector2(cx + earW * 0.28f, baseY - inset * 0.25f);
            var iTip = new Vector2(cx + earW * lean, baseY - earH * 0.66f);
            dl.AddTriangleFilled(iLeft, iTip, iRight, accentCol);
        }
    }

    /// <summary>
    /// 样式 3（heart）：纯凸图元拼接爱心（2 个上部重叠圆 + 1 个下部倒三角，避免凹多边形问题）。
    /// </summary>
    private static void DrawHeart(ImDrawListPtr dl, Vector2 center, float size, uint col)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(size) || size < 1.5f)
            return;

        float r = size * 0.42f;
        var leftLobe = new Vector2(center.X - r * 0.72f, center.Y - r * 0.25f);
        var rightLobe = new Vector2(center.X + r * 0.72f, center.Y - r * 0.25f);
        var bottomTip = new Vector2(center.X, center.Y + size * 0.78f);

        dl.AddCircleFilled(leftLobe, r, col, 14);
        dl.AddCircleFilled(rightLobe, r, col, 14);
        dl.AddTriangleFilled(
            new Vector2(leftLobe.X - r * 0.88f, leftLobe.Y + r * 0.30f),
            new Vector2(rightLobe.X + r * 0.88f, rightLobe.Y + r * 0.30f),
            bottomTip,
            col);
    }

    /// <summary>
    /// 样式 4（star）：五角星三角剖分（5 个外尖凸三角 + 1 个中心凸五边形，绝不向 AddConvexPolyFilled 传凹多边形）。
    /// </summary>
    private static void DrawStar(ImDrawListPtr dl, Vector2 center, float size, uint col)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(size) || size < 1.5f)
            return;

        float rOuter = size * 0.92f;
        float rInner = size * 0.40f;
        Span<Vector2> innerPts = stackalloc Vector2[5];
        Span<Vector2> outerPts = stackalloc Vector2[5];

        for (int i = 0; i < 5; i++)
        {
            float aOuter = -MathF.PI * 0.5f + i * (MathF.PI * 2f / 5f);
            float aInner = aOuter + MathF.PI / 5f;
            outerPts[i] = new Vector2(center.X + MathF.Cos(aOuter) * rOuter, center.Y + MathF.Sin(aOuter) * rOuter);
            innerPts[i] = new Vector2(center.X + MathF.Cos(aInner) * rInner, center.Y + MathF.Sin(aInner) * rInner);
        }

        dl.AddConvexPolyFilled(ref innerPts[0], 5, col);
        for (int i = 0; i < 5; i++)
        {
            var prevInner = innerPts[(i + 4) % 5];
            dl.AddTriangleFilled(prevInner, outerPts[i], innerPts[i], col);
        }
    }

    /// <summary>
    /// 样式 5（cloud）与样式 9（petal）：上下边缘圆润波浪/花瓣蕾丝。
    /// 先画外描边圆簇，再叠加内缩填充圆簇与主体填充，形成干净连续的云朵或花瓣外廓。
    /// </summary>
    private static void DrawScallopedEdgePlate(
        ImDrawListPtr dl,
        Vector2 pMin,
        Vector2 pMax,
        float radius,
        float outerWidth,
        float innerInset,
        float innerWidth,
        uint fillCol,
        uint outerCol,
        uint innerCol,
        bool isCloud)
    {
        float w = pMax.X - pMin.X;
        float h = pMax.Y - pMin.Y;
        float bumpR = isCloud ? h * 0.24f : h * 0.14f;
        float margin = MathF.Min(w * 0.35f, MathF.Max(radius * 0.65f, bumpR));
        float spanW = MathF.Max(0f, w - margin * 2f);
        float stepTarget = isCloud ? bumpR * 1.45f : bumpR * 1.65f;
        int count = stepTarget > 0.5f
            ? Math.Clamp((int)MathF.Floor(spanW / stepTarget) + 1, 2, isCloud ? 10 : 16)
            : 2;

        float topY = pMin.Y + (isCloud ? bumpR * 0.15f : 0f);
        float botY = pMax.Y - (isCloud ? bumpR * 0.15f : 0f);
        float outerR = bumpR + outerWidth * 0.5f;
        float innerR = MathF.Max(1f, bumpR - outerWidth * 0.5f);

        // 1. 外轮廓层：外描边矩形 + 上下边缘描边圆瓣
        dl.AddRect(pMin, pMax, outerCol, radius, ImDrawFlags.RoundCornersAll, outerWidth);
        for (int i = 0; i < count; i++)
        {
            float t = count <= 1 ? 0.5f : i / (float)(count - 1);
            float cx = pMin.X + margin + spanW * t;
            dl.AddCircleFilled(new Vector2(cx, topY), outerR, outerCol, 14);
            dl.AddCircleFilled(new Vector2(cx, botY), outerR, outerCol, 14);
        }

        // 2. 填充层：主体圆角矩形 + 上下边缘内缩填充圆瓣（盖掉圆瓣内部接缝）
        dl.AddRectFilled(pMin, pMax, fillCol, radius, ImDrawFlags.RoundCornersAll);
        for (int i = 0; i < count; i++)
        {
            float t = count <= 1 ? 0.5f : i / (float)(count - 1);
            float cx = pMin.X + margin + spanW * t;
            dl.AddCircleFilled(new Vector2(cx, topY), innerR, fillCol, 14);
            dl.AddCircleFilled(new Vector2(cx, botY), innerR, fillCol, 14);
        }

        // 3. 可选内描边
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
    }

    /// <summary>
    /// 样式 6（bubble）：左右端盖内的三颗渐进大小圆点泡泡（带微弱高光点）。
    /// </summary>
    private static void DrawBubbleCluster(
        ImDrawListPtr dl,
        Vector2 center,
        float size,
        uint accentCol,
        uint highlightCol,
        bool flipX)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(size) || size < 1.5f)
            return;

        float dir = flipX ? -1f : 1f;
        var b1 = new Vector2(center.X - dir * size * 0.25f, center.Y + size * 0.10f);
        var b2 = new Vector2(center.X + dir * size * 0.42f, center.Y - size * 0.34f);
        var b3 = new Vector2(center.X + dir * size * 0.52f, center.Y + size * 0.36f);

        float r1 = size * 0.46f;
        float r2 = size * 0.28f;
        float r3 = size * 0.18f;

        dl.AddCircleFilled(b1, r1, accentCol, 14);
        dl.AddCircleFilled(b1 + new Vector2(-r1 * 0.3f, -r1 * 0.3f), MathF.Max(0.8f, r1 * 0.26f), highlightCol, 8);
        dl.AddCircleFilled(b2, r2, accentCol, 12);
        dl.AddCircleFilled(b3, r3, accentCol, 10);
    }

    /// <summary>
    /// 样式 7（bow）：顶部中央蝴蝶结（左右两个圆润扇叶 = 凸三角 + 外端圆润弧 + 中央圆结）。
    /// </summary>
    private static void DrawBow(
        ImDrawListPtr dl,
        Vector2 center,
        float size,
        uint accentCol,
        uint outerCol,
        uint fillCol)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(size) || size < 1.5f)
            return;

        float wingW = size * 1.15f;
        float wingH = size * 0.62f;
        float lobeR = wingH * 0.52f;

        // 左扇叶（凸三角 + 末端圆弧）
        var lTop = new Vector2(center.X - wingW, center.Y - wingH * 0.55f);
        var lBot = new Vector2(center.X - wingW, center.Y + wingH * 0.55f);
        dl.AddTriangleFilled(center, lTop, lBot, accentCol);
        dl.AddCircleFilled(new Vector2(center.X - wingW * 0.92f, center.Y), lobeR, accentCol, 12);

        // 右扇叶（凸三角 + 末端圆弧）
        var rTop = new Vector2(center.X + wingW, center.Y - wingH * 0.55f);
        var rBot = new Vector2(center.X + wingW, center.Y + wingH * 0.55f);
        dl.AddTriangleFilled(center, rTop, rBot, accentCol);
        dl.AddCircleFilled(new Vector2(center.X + wingW * 0.92f, center.Y), lobeR, accentCol, 12);

        // 中央结扣
        float knotR = size * 0.34f;
        dl.AddCircleFilled(center, knotR + 0.8f, outerCol, 12);
        dl.AddCircleFilled(center, knotR, fillCol, 12);
        dl.AddCircleFilled(center, knotR * 0.55f, accentCol, 10);
    }

    /// <summary>
    /// 样式 10（diamond）：八角形切角铭牌（凸八边形主体 + 外描边 + 内缩切角描边 + 左右小菱形点缀）。
    /// </summary>
    private static void DrawOctagonDiamondPlate(
        ImDrawListPtr dl,
        Vector2 pMin,
        Vector2 pMax,
        float cornerRatio,
        float outerWidth,
        float innerInset,
        float innerWidth,
        uint fillCol,
        uint outerCol,
        uint innerCol,
        uint accentCol,
        float decorScale)
    {
        float w = pMax.X - pMin.X;
        float h = pMax.Y - pMin.Y;
        float chamfer = MathF.Max(2f, MathF.Min(w, h) * 0.32f * Math.Clamp(cornerRatio, 0.25f, 1f));

        Span<Vector2> oct = stackalloc Vector2[8];
        FillChamferedOctagon(pMin, pMax, chamfer, oct);

        dl.AddConvexPolyFilled(ref oct[0], 8, fillCol);
        dl.AddPolyline(ref oct[0], 8, outerCol, ImDrawFlags.Closed, outerWidth);

        if (innerWidth > 0.05f)
        {
            var iMin = pMin + new Vector2(innerInset, innerInset);
            var iMax = pMax - new Vector2(innerInset, innerInset);
            if (iMax.X > iMin.X + 4f && iMax.Y > iMin.Y + 4f)
            {
                float innerChamfer = MathF.Max(1.5f, MathF.Min(iMax.X - iMin.X, iMax.Y - iMin.Y) * 0.28f * Math.Clamp(cornerRatio, 0.25f, 1f));
                Span<Vector2> innerOct = stackalloc Vector2[8];
                FillChamferedOctagon(iMin, iMax, innerChamfer, innerOct);
                dl.AddPolyline(ref innerOct[0], 8, innerCol, ImDrawFlags.Closed, innerWidth);
            }
        }

        // 左右两端小菱形点缀
        float dSize = h * 0.18f * decorScale;
        float offset = MathF.Min(w * 0.20f, MathF.Max(chamfer * 0.95f, innerInset + dSize * 1.3f));
        float midY = (pMin.Y + pMax.Y) * 0.5f;
        if ((pMax.X - offset) - (pMin.X + offset) > dSize * 3f)
        {
            DrawSmallDiamond(dl, new Vector2(pMin.X + offset, midY), dSize, accentCol);
            DrawSmallDiamond(dl, new Vector2(pMax.X - offset, midY), dSize, accentCol);
        }
    }

    private static void FillChamferedOctagon(Vector2 min, Vector2 max, float c, Span<Vector2> dst)
    {
        float safeC = MathF.Min(c, MathF.Min(max.X - min.X, max.Y - min.Y) * 0.45f);
        dst[0] = new Vector2(min.X + safeC, min.Y);
        dst[1] = new Vector2(max.X - safeC, min.Y);
        dst[2] = new Vector2(max.X, min.Y + safeC);
        dst[3] = new Vector2(max.X, max.Y - safeC);
        dst[4] = new Vector2(max.X - safeC, max.Y);
        dst[5] = new Vector2(min.X + safeC, max.Y);
        dst[6] = new Vector2(min.X, max.Y - safeC);
        dst[7] = new Vector2(min.X, min.Y + safeC);
    }

    private static void DrawSmallDiamond(ImDrawListPtr dl, Vector2 center, float size, uint col)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || size < 1.2f)
            return;

        Span<Vector2> pts = stackalloc Vector2[4];
        pts[0] = new Vector2(center.X, center.Y - size);
        pts[1] = new Vector2(center.X + size * 0.78f, center.Y);
        pts[2] = new Vector2(center.X, center.Y + size);
        pts[3] = new Vector2(center.X - size * 0.78f, center.Y);
        dl.AddConvexPolyFilled(ref pts[0], 4, col);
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
        ImFontPtr selectedFont,
        ImFontPtr fallbackFont,
        float fontSize,
        float letterSpacing,
        string displayName,
        int runeCount,
        Span<RuneFontSlot> runeFontSlots,
        Span<float> runeAdvances)
    {
        bool hasSelected = !selectedFont.IsNull && selectedFont.IsLoaded();
        bool hasFallback = !fallbackFont.IsNull && fallbackFont.IsLoaded();

        if ((hasSelected || hasFallback)
            && runeFontSlots.Length >= runeCount
            && runeAdvances.Length >= runeCount)
        {
            float totalW = 0f;
            float maxH = 0f;
            int idx = 0;
            int renderedCount = 0;
            bool usedSelected = false;
            bool usedFallback = false;
            bool aborted = false;
            Span<byte> utf8 = stackalloc byte[4];

            foreach (var rune in displayName.EnumerateRunes())
            {
                if (idx >= runeCount)
                    break;

                int len = rune.EncodeToUtf8(utf8);
                ReadOnlySpan<byte> slice = utf8[..len];

                RuneFontSlot slot = RuneFontSlot.Skip;
                Vector2 sz = default;

                if (hasSelected && HasGlyph(selectedFont, rune))
                {
                    var candidate = ImGui.CalcTextSizeA(selectedFont, fontSize, float.MaxValue, 0f, slice, out _);
                    if (float.IsFinite(candidate.X) && float.IsFinite(candidate.Y) && candidate.X > 0.1f && candidate.Y > 0.1f)
                    {
                        slot = RuneFontSlot.Selected;
                        sz = candidate;
                    }
                }

                if (slot == RuneFontSlot.Skip && hasFallback && HasGlyph(fallbackFont, rune))
                {
                    var candidate = ImGui.CalcTextSizeA(fallbackFont, fontSize, float.MaxValue, 0f, slice, out _);
                    if (float.IsFinite(candidate.X) && float.IsFinite(candidate.Y) && candidate.X > 0.1f && candidate.Y > 0.1f)
                    {
                        slot = RuneFontSlot.Fallback;
                        sz = candidate;
                    }
                    else
                    {
                        // 回退字体也测出异常尺寸，安全降级整串绘制
                        aborted = true;
                        break;
                    }
                }

                runeFontSlots[idx] = slot;
                if (slot == RuneFontSlot.Skip)
                {
                    runeAdvances[idx] = 0f;
                }
                else
                {
                    runeAdvances[idx] = sz.X;
                    totalW += sz.X;
                    if (sz.Y > maxH)
                        maxH = sz.Y;
                    renderedCount++;
                    if (slot == RuneFontSlot.Selected) usedSelected = true;
                    else usedFallback = true;
                }

                idx++;
            }

            if (!aborted && idx == runeCount && renderedCount > 0)
            {
                if (renderedCount > 1 && float.IsFinite(letterSpacing))
                    totalW += letterSpacing * (renderedCount - 1);

                var measured = new Vector2(totalW, maxH);
                if (IsValidTextSize(measured))
                {
                    TextRenderMode resolvedMode = (usedSelected, usedFallback) switch
                    {
                        (true, true) => TextRenderMode.MixedFontPerChar,
                        (true, false) => TextRenderMode.SelectedFontPerChar,
                        _ => TextRenderMode.DefaultFontPerChar,
                    };
                    return (
                        new Vector2(Math.Clamp(measured.X, 1f, 1200f), Math.Clamp(measured.Y, 8f, 120f)),
                        resolvedMode);
                }
            }
        }

        // 兜底：无可用字形或测量异常时，回退默认字体整串绘制
        var defaultSize = ImGui.CalcTextSize(displayName);
        if (IsValidTextSize(defaultSize))
        {
            return (
                new Vector2(Math.Clamp(defaultSize.X, 1f, 1200f), Math.Clamp(defaultSize.Y, 8f, 120f)),
                TextRenderMode.BasicDefaultWholeString);
        }

        // 极端兜底：即使默认字体也返回异常尺寸，合成有限安全尺寸防止后续几何 NaN
        float fallbackW = Math.Clamp(Math.Max(1, runeCount) * fontSize * 0.65f, fontSize, 800f);
        float fallbackH = Math.Clamp(fontSize, 10f, 60f);
        return (new Vector2(fallbackW, fallbackH), TextRenderMode.BasicDefaultWholeString);
    }

    private static (uint[] Fill, uint[] Edge) GetOrComputePlateColors(
        NameplateProfile profile,
        int runeCount,
        Palette palette)
    {
        bool animated = EffectRenderer.IsAnimated(profile);
        int fillMode = EffectRenderer.NormalizeFillMode(profile.FillMode);
        int edgeMode = EffectRenderer.NormalizeEdgeMode(profile.EdgeMode);
        float edgeIntensity = EffectRenderer.NormalizeEdgeIntensity(profile.EdgeIntensity);
        float speed = float.IsFinite(profile.FlowSpeed) ? Math.Clamp(profile.FlowSpeed, 0.1f, 5.0f) : 1.0f;

        var key = new PlateColorCacheKey(
            runeCount,
            (int)EffectRenderer.NormalizeEffect(profile.EffectId),
            palette.ContentHash,
            fillMode,
            fillMode == 1 ? (profile.FillColorHex ?? string.Empty) : string.Empty,
            profile.EdgeEnabled,
            profile.EdgeEnabled ? edgeMode : -1,
            (profile.EdgeEnabled && edgeMode == 1) ? (profile.EdgeColorHex ?? string.Empty) : string.Empty,
            profile.EdgeEnabled ? (int)MathF.Round(edgeIntensity * 1000f) : 0,
            animated ? (int)MathF.Round(speed * 100f) : 0);

        if (!animated)
        {
            if (StaticColorCache.TryGetValue(key, out var cached))
                return cached;

            var computed = ComputePlateColorArrays(profile, runeCount, palette);
            if (StaticColorCache.Count >= MaxStaticColorCacheEntries)
                StaticColorCache.Clear();
            StaticColorCache[key] = computed;
            return computed;
        }

        long frame = EffectClock.ElapsedMs / 16;
        if (frame != lastAnimatedColorFrame)
        {
            AnimatedColorCache.Clear();
            lastAnimatedColorFrame = frame;
        }

        var animKey = (key, frame);
        if (AnimatedColorCache.TryGetValue(animKey, out var cachedAnim))
            return cachedAnim;

        var computedAnim = ComputePlateColorArrays(profile, runeCount, palette);
        AnimatedColorCache[animKey] = computedAnim;
        return computedAnim;
    }

    private static (uint[] Fill, uint[] Edge) ComputePlateColorArrays(
        NameplateProfile profile,
        int runeCount,
        Palette palette)
    {
        Vector3[]? rented = null;
        Span<Vector3> fillRgb = runeCount <= StackAllocColorLimit
            ? stackalloc Vector3[runeCount]
            : (rented = ArrayPool<Vector3>.Shared.Rent(runeCount * 2)).AsSpan(0, runeCount);
        Span<Vector3> edgeRgb = runeCount <= StackAllocColorLimit
            ? stackalloc Vector3[runeCount]
            : rented!.AsSpan(runeCount, runeCount);

        try
        {
            EffectRenderer.ComputePlateColors(profile, runeCount, palette, fillRgb, edgeRgb);

            var fillCols = new uint[runeCount];
            var edgeCols = new uint[runeCount];
            for (int i = 0; i < runeCount; i++)
            {
                fillCols[i] = ToImColor(fillRgb[i], 1.0f);
                edgeCols[i] = ToImColor(edgeRgb[i], 1.0f);
            }
            return (fillCols, edgeCols);
        }
        finally
        {
            if (rented != null)
                ArrayPool<Vector3>.Shared.Return(rented);
        }
    }

    private static void DrawStyledText(
        ImDrawListPtr drawList,
        TextRenderMode mode,
        ImFontPtr selectedFont,
        ImFontPtr fallbackFont,
        float fontSize,
        float scale,
        float letterSpacing,
        float outlineOffset,
        bool edgeEnabled,
        bool simulateItalic,
        string displayName,
        int runeCount,
        ReadOnlySpan<RuneFontSlot> runeFontSlots,
        ReadOnlySpan<float> runeAdvances,
        Vector2 origin,
        uint[] fillColors,
        uint[] edgeColors)
    {
        if (fillColors.Length == 0 || edgeColors.Length == 0)
            return;

        if (mode is TextRenderMode.SelectedFontPerChar or TextRenderMode.MixedFontPerChar or TextRenderMode.DefaultFontPerChar
            && runeFontSlots.Length >= runeCount
            && runeAdvances.Length >= runeCount)
        {
            float baseY = simulateItalic
                ? origin.Y + 0.125f * scale * Math.Max(0, runeCount - 1)
                : origin.Y;
            float curX = origin.X;
            int idx = 0;
            int drawnIdx = 0;
            Span<byte> utf8 = stackalloc byte[4];

            foreach (var rune in displayName.EnumerateRunes())
            {
                if (idx >= runeCount)
                    break;

                var slot = runeFontSlots[idx];
                if (slot == RuneFontSlot.Skip)
                {
                    idx++;
                    continue;
                }

                ImFontPtr glyphFont = slot == RuneFontSlot.Selected ? selectedFont : fallbackFont;
                if (glyphFont.IsNull || !glyphFont.IsLoaded())
                {
                    idx++;
                    continue;
                }

                int len = rune.EncodeToUtf8(utf8);
                ReadOnlySpan<byte> slice = utf8[..len];
                float charY = simulateItalic ? baseY - 0.25f * scale * drawnIdx : baseY;
                var charPos = new Vector2(curX, charY);

                if (float.IsFinite(charPos.X) && float.IsFinite(charPos.Y))
                {
                    uint fillCol = fillColors[Math.Min(idx, fillColors.Length - 1)];
                    if (edgeEnabled)
                    {
                        uint edgeCol = edgeColors[Math.Min(idx, edgeColors.Length - 1)];
                        DrawFourWayOutline(drawList, glyphFont, fontSize, charPos, outlineOffset, edgeCol, slice);
                    }
                    drawList.AddText(glyphFont, fontSize, charPos, fillCol, slice);
                }

                float adv = runeAdvances[idx];
                if (float.IsFinite(adv) && adv > 0f)
                    curX += adv + letterSpacing;
                drawnIdx++;
                idx++;
            }
            return;
        }

        // 回退整串绘制（安全兜底，无逐字符调用）
        if (edgeEnabled)
        {
            uint edgeCol = edgeColors[0];
            drawList.AddText(origin + new Vector2(-outlineOffset, 0f), edgeCol, displayName);
            drawList.AddText(origin + new Vector2(outlineOffset, 0f), edgeCol, displayName);
            drawList.AddText(origin + new Vector2(0f, -outlineOffset), edgeCol, displayName);
            drawList.AddText(origin + new Vector2(0f, outlineOffset), edgeCol, displayName);
        }
        drawList.AddText(origin, fillColors[0], displayName);
    }

    private static void DrawFourWayOutline(
        ImDrawListPtr drawList,
        ImFontPtr font,
        float fontSize,
        Vector2 pos,
        float offset,
        uint edgeCol,
        ReadOnlySpan<byte> slice)
    {
        if (!float.IsFinite(offset) || offset <= 0.05f)
            return;

        drawList.AddText(font, fontSize, pos + new Vector2(-offset, 0f), edgeCol, slice);
        drawList.AddText(font, fontSize, pos + new Vector2(offset, 0f), edgeCol, slice);
        drawList.AddText(font, fontSize, pos + new Vector2(0f, -offset), edgeCol, slice);
        drawList.AddText(font, fontSize, pos + new Vector2(0f, offset), edgeCol, slice);
    }

    private static unsafe bool HasGlyph(ImFontPtr font, Rune rune)
    {
        if (font.IsNull || !font.IsLoaded() || !rune.IsBmp)
            return false;

        try
        {
            return font.FindGlyphNoFallback((ushort)rune.Value) != null;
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
