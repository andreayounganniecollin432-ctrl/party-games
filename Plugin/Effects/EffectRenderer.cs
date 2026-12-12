using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Game.Text.SeStringHandling;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Effects;

/// <summary>
/// 字体特效渲染器：把 Text + NameplateProfile + Palette 渲染为 Lumina/Dalamud SeString。
/// 按 Rune 遍历（避免拆分代理对），n &lt;= 96 栈分配，n &gt; 96 租用 ArrayPool，静态/动画分层缓存。
/// </summary>
public static class EffectRenderer
{
    private const int StackAllocLimit = 96;
    private const int MaxStaticCacheEntries = 512;
    private const string DefaultFillColorHex = "#FFFFFF";
    private const string DefaultEdgeColorHex = "#3A1C2E";
    private const float DefaultEdgeIntensity = 0.45f;
    private const float MinEdgeIntensity = 0.2f;
    private const float MaxEdgeIntensity = 1.5f;

    private static readonly Dictionary<StaticKey, SeString> StaticCache = new();
    private static readonly Dictionary<(StaticKey Key, long Frame), SeString> AnimatedCache = new();
    private static long lastAnimatedFrame = -1;

    private readonly record struct StaticKey(
        string Text,
        int EffectId,
        ulong PaletteHash,
        int SpeedBucket,
        int EdgeBucket,
        int FillMode,
        uint FillColorRgba,
        bool EdgeEnabled,
        int EdgeMode,
        uint EdgeColorRgba,
        int EdgeIntensityBucket);

    /// <summary>
    /// 规范化 EffectId。P2 起 10 种特效全部实现，只把越界值降级为 Static。
    /// </summary>
    public static TextEffect NormalizeEffect(int effectId) => effectId switch
    {
        >= (int)TextEffect.Static and <= (int)TextEffect.Fade => (TextEffect)effectId,
        _ => TextEffect.Static,
    };

    /// <summary>规范化主色模式：仅 0（跟随特效）与 1（固定颜色），其余回落 0。</summary>
    public static int NormalizeFillMode(int fillMode) => fillMode == 1 ? 1 : 0;

    /// <summary>规范化描边模式：0（跟随主色）、1（固定颜色）、2（独立炫彩），其余回落 0。</summary>
    public static int NormalizeEdgeMode(int edgeMode) => edgeMode is 1 or 2 ? edgeMode : 0;

    /// <summary>规范化描边强度倍率到 [0.2, 1.5]，非有限数回落默认值 0.45。</summary>
    public static float NormalizeEdgeIntensity(float intensity)
        => float.IsFinite(intensity)
            ? Math.Clamp(intensity, MinEdgeIntensity, MaxEdgeIntensity)
            : DefaultEdgeIntensity;

    /// <summary>空值/空白 Hex 回落默认色值，避免空引用。</summary>
    public static string NormalizeHexOrDefault(string? hex, string fallback)
        => string.IsNullOrWhiteSpace(hex) ? fallback : hex;

    public static bool IsAnimated(TextEffect effect)
        => effect is not TextEffect.Static and not TextEffect.Gradient;

    public static bool IsAnimated(NameplateProfile profile)
    {
        if (profile.EffectId < 0)
            profile.Migrate();

        bool usesEffect = NormalizeFillMode(profile.FillMode) == 0
            || (profile.EdgeEnabled && NormalizeEdgeMode(profile.EdgeMode) == 2);
        return usesEffect && IsAnimated(NormalizeEffect(profile.EffectId));
    }

    public static void ClearCaches()
    {
        StaticCache.Clear();
        AnimatedCache.Clear();
        lastAnimatedFrame = -1;
    }

    /// <summary>主入口：生成带真彩色前景/描边的 SeString。</summary>
    public static SeString Build(string text, NameplateProfile p, Palette palette)
    {
        if (string.IsNullOrEmpty(text))
            return SeString.Empty;

        // 远端旧版本玩家的 Profile 可能还没迁移过，这里兜底，避免 (TextEffect)(-1) 越界
        if (p.EffectId < 0)
            p.Migrate();

        var effect = NormalizeEffect(p.EffectId);

        int n = 0;
        foreach (var _ in text.EnumerateRunes())
            n++;
        if (n == 0)
            return SeString.Empty;

        int fillMode = NormalizeFillMode(p.FillMode);
        bool edgeEnabled = p.EdgeEnabled;
        int edgeMode = NormalizeEdgeMode(p.EdgeMode);
        var fillRgb = ColorHelper.HexToVector3(NormalizeHexOrDefault(p.FillColorHex, DefaultFillColorHex));
        var edgeRgb = ColorHelper.HexToVector3(NormalizeHexOrDefault(p.EdgeColorHex, DefaultEdgeColorHex));
        float edgeIntensity = NormalizeEdgeIntensity(p.EdgeIntensity);

        float speed = Math.Clamp(p.FlowSpeed, 0.1f, 5.0f);
        bool usesEffect = fillMode == 0 || (edgeEnabled && edgeMode == 2);
        bool animated = usesEffect && IsAnimated(effect);
        int speedBucket = animated ? (int)MathF.Round(speed * 100f) : 0;
        int edgeBucket = (int)MathF.Round(Math.Clamp(p.EdgeStrength, 0f, 1f) * 100f);

        int keyEffect = usesEffect ? (int)effect : -1;
        ulong keyPaletteHash = usesEffect ? palette.ContentHash : 0UL;
        uint fillColorRgba = fillMode == 1 ? PaletteUtil.ToRgba(fillRgb) : 0u;
        uint edgeColorRgba = (edgeEnabled && edgeMode == 1) ? PaletteUtil.ToRgba(edgeRgb) : 0u;
        int edgeIntensityBucket = edgeEnabled ? (int)MathF.Round(edgeIntensity * 1000f) : 0;

        var key = new StaticKey(
            text,
            keyEffect,
            keyPaletteHash,
            speedBucket,
            edgeBucket,
            fillMode,
            fillColorRgba,
            edgeEnabled,
            edgeEnabled ? edgeMode : -1,
            edgeColorRgba,
            edgeIntensityBucket);

        if (!animated)
        {
            if (StaticCache.TryGetValue(key, out var cachedStatic))
                return cachedStatic;

            var built = BuildCore(effect, text, n, speed, palette, fillMode, fillRgb, edgeEnabled, edgeMode, edgeRgb, edgeIntensity);
            if (StaticCache.Count >= MaxStaticCacheEntries)
                StaticCache.Clear();
            StaticCache[key] = built;
            return built;
        }

        long frame = EffectClock.ElapsedMs / 16;
        if (frame != lastAnimatedFrame)
        {
            AnimatedCache.Clear();
            lastAnimatedFrame = frame;
        }

        var animKey = (key, frame);
        if (AnimatedCache.TryGetValue(animKey, out var cachedAnim))
            return cachedAnim;

        var builtAnim = BuildCore(effect, text, n, speed, palette, fillMode, fillRgb, edgeEnabled, edgeMode, edgeRgb, edgeIntensity);
        AnimatedCache[animKey] = builtAnim;
        return builtAnim;
    }

    /// <summary>
    /// 供自定义铭牌（CustomPlateRenderer）复用的逐字符取色入口。
    /// 直接复用与普通名牌完全一致的 FillMode / EdgeEnabled / EdgeMode / EdgeIntensity / TextEffect 算法，
    /// 杜绝两套取色逻辑漂移。
    /// </summary>
    public static void ComputePlateColors(
        NameplateProfile p,
        int runeCount,
        Palette palette,
        Span<Vector3> fill,
        Span<Vector3> edge)
    {
        if (p == null || runeCount <= 0)
            return;

        int n = Math.Min(runeCount, Math.Min(fill.Length, edge.Length));
        if (n <= 0)
            return;

        if (p.EffectId < 0)
            p.Migrate();

        var effect = NormalizeEffect(p.EffectId);
        int fillMode = NormalizeFillMode(p.FillMode);
        bool edgeEnabled = p.EdgeEnabled;
        int edgeMode = NormalizeEdgeMode(p.EdgeMode);
        var fillRgb = ColorHelper.HexToVector3(NormalizeHexOrDefault(p.FillColorHex, DefaultFillColorHex));
        var edgeRgb = ColorHelper.HexToVector3(NormalizeHexOrDefault(p.EdgeColorHex, DefaultEdgeColorHex));
        float edgeIntensity = NormalizeEdgeIntensity(p.EdgeIntensity);
        float speed = float.IsFinite(p.FlowSpeed) ? Math.Clamp(p.FlowSpeed, 0.1f, 5.0f) : 1.0f;

        ComputeColorsCore(
            effect, n, speed, palette,
            fillMode, fillRgb,
            edgeEnabled, edgeMode, edgeRgb, edgeIntensity,
            fill[..n], edge[..n]);
    }

    private static SeString BuildCore(
        TextEffect effect,
        string text,
        int n,
        float speed,
        Palette palette,
        int fillMode,
        Vector3 fillRgb,
        bool edgeEnabled,
        int edgeMode,
        Vector3 edgeRgb,
        float edgeIntensity)
    {
        int[]? rented = null;
        Vector3[]? rentedRgb = null;

        Span<uint> fg = n <= StackAllocLimit
            ? stackalloc uint[n]
            : MemoryMarshal.Cast<int, uint>((rented = ArrayPool<int>.Shared.Rent(n * 2)).AsSpan(0, n));
        Span<uint> edge = n <= StackAllocLimit
            ? stackalloc uint[n]
            : MemoryMarshal.Cast<int, uint>(rented!.AsSpan(n, n));

        Span<Vector3> fillRgbBuf = n <= StackAllocLimit
            ? stackalloc Vector3[n]
            : (rentedRgb = ArrayPool<Vector3>.Shared.Rent(n * 2)).AsSpan(0, n);
        Span<Vector3> edgeRgbBuf = n <= StackAllocLimit
            ? stackalloc Vector3[n]
            : rentedRgb!.AsSpan(n, n);

        try
        {
            ComputeColorsCore(
                effect, n, speed, palette,
                fillMode, fillRgb,
                edgeEnabled, edgeMode, edgeRgb, edgeIntensity,
                fillRgbBuf, edgeRgbBuf);

            for (int i = 0; i < n; i++)
            {
                fg[i] = PaletteUtil.ToRgba(fillRgbBuf[i]);
                edge[i] = PaletteUtil.ToRgba(edgeRgbBuf[i]);
            }

            return Emit(text, fg, edge);
        }
        finally
        {
            if (rented != null)
                ArrayPool<int>.Shared.Return(rented);
            if (rentedRgb != null)
                ArrayPool<Vector3>.Shared.Return(rentedRgb);
        }
    }

    /// <summary>
    /// 普通名牌与自定义铭牌共用的唯一取色核心（输出 0~1 有限 RGB）。
    /// </summary>
    private static void ComputeColorsCore(
        TextEffect effect,
        int n,
        float speed,
        Palette palette,
        int fillMode,
        Vector3 fillRgb,
        bool edgeEnabled,
        int edgeMode,
        Vector3 edgeRgb,
        float edgeIntensity,
        Span<Vector3> fillOut,
        Span<Vector3> edgeOut)
    {
        double t = EffectClock.Seconds;

        // 阶段 A：主色
        if (fillMode == 1)
        {
            var clampedFill = ClampRgb(fillRgb);
            fillOut.Fill(clampedFill);
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                fillOut[i] = ClampRgb(SampleEffect(effect, i, n, t, speed, palette));
            }
        }

        // 阶段 B：描边
        // 游戏强制绘制描边，无法彻底关闭；EdgeEnabled == false 时让描边色 = 主色，视觉上隐形。
        if (!edgeEnabled)
        {
            fillOut.CopyTo(edgeOut);
            return;
        }

        if (edgeMode == 0)
        {
            for (int i = 0; i < n; i++)
                edgeOut[i] = ClampRgb(fillOut[i] * edgeIntensity);
        }
        else if (edgeMode == 1)
        {
            edgeOut.Fill(ClampRgb(edgeRgb * edgeIntensity));
        }
        else
        {
            float edgeSpeed = speed * 0.6f;
            for (int i = 0; i < n; i++)
            {
                edgeOut[i] = ClampRgb(SampleEffect(effect, i + 3, n, t, edgeSpeed, palette) * edgeIntensity);
            }
        }
    }

    private static Vector3 ClampRgb(Vector3 rgb)
    {
        if (!float.IsFinite(rgb.X) || !float.IsFinite(rgb.Y) || !float.IsFinite(rgb.Z))
            return Vector3.One;
        return Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
    }

    /// <summary>
    /// 供 UI 卡片预览色带调用：按指定特效算法与当前 EffectClock 采样第 index/totalSamples 个点的 RGB（0~1）。
    /// </summary>
    public static Vector3 SampleEffectColor(
        TextEffect effect,
        int index,
        int totalSamples,
        float speed,
        Palette palette)
    {
        int safeTotal = Math.Max(1, totalSamples);
        float safeSpeed = float.IsFinite(speed) ? Math.Clamp(speed, 0.1f, 5.0f) : 1.0f;
        var rgb = SampleEffect(effect, index, safeTotal, EffectClock.Seconds, safeSpeed, palette);
        if (!float.IsFinite(rgb.X) || !float.IsFinite(rgb.Y) || !float.IsFinite(rgb.Z))
            return Vector3.One;
        return Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
    }

    /// <summary>
    /// 按特效算法采样单个字符的 RGB（0~1）。
    /// 主色阶段与独立炫彩描边阶段共用同一套逻辑，避免两套算法漂移。
    /// </summary>
    private static Vector3 SampleEffect(
        TextEffect effect,
        int index,
        int n,
        double t,
        float speed,
        Palette palette)
    {
        switch (effect)
        {
            case TextEffect.Static:
                return palette.SampleAt(0.0, 0f, 0);

            case TextEffect.Gradient:
            {
                double pos = n <= 1 ? 0.0 : (double)index * (palette.Length - 1) / (n - 1);
                return palette.SampleAtPosition(pos);
            }

            case TextEffect.GradientWave:
                return palette.SampleAt(t, speed, index, 12f);

            case TextEffect.GradientPulse:
                return palette.SampleAt(t, speed, 0, 12f);

            case TextEffect.Rainbow:
            {
                double hue = index * 0.08 - t * speed * 0.15;
                hue -= Math.Floor(hue);
                return PaletteUtil.HsvToRgb((float)hue, 0.72f, 1.0f);
            }

            case TextEffect.Aurora:
            {
                var baseCol = palette.SampleAt(t, speed, index, 10f);
                float mod = (float)(0.75 + 0.25 * Math.Sin(t * 1.2 + index * 0.5));
                return baseCol * mod;
            }

            case TextEffect.Neon:
            {
                var baseCol = palette.SampleAt(t, speed, 0, 6f);
                return Vector3.Clamp(baseCol * 1.25f, Vector3.Zero, Vector3.One);
            }

            case TextEffect.Fire:
                // 负相位 = 反向流动（视觉上向上窜）
                return palette.SampleAt(-t, speed, index * 3, 10f);

            case TextEffect.Ice:
                return palette.SampleAt(t, speed * 0.4f, index, 6f);

            case TextEffect.Fade:
            {
                // 整段明暗呼吸，用颜色亮度而不是 alpha
                float breath = 0.55f + 0.45f * MathF.Sin((float)(t * 2.0));
                return palette.SampleAt(t, speed, 0, 8f) * breath;
            }

            default:
                return palette.SampleAt(0.0, 0f, 0);
        }
    }

    private static SeString Emit(string text, ReadOnlySpan<uint> fg, ReadOnlySpan<uint> edge)
    {
        var lb = new Lumina.Text.SeStringBuilder();
        int i = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var c = fg[i];
            lb.PushColorRgba((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));

            var e = edge[i];
            lb.PushEdgeColorRgba((byte)e, (byte)(e >> 8), (byte)(e >> 16), (byte)(e >> 24));

            lb.Append(rune);
            lb.PopEdgeColor();
            lb.PopColor();
            i++;
        }
        return SeString.Parse(lb.GetViewAsSpan());
    }
}
