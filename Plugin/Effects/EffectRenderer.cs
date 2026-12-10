using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Game.Text.SeStringHandling;
using NameplateSync.Models;

namespace NameplateSync.Effects;

/// <summary>
/// 字体特效渲染器：把 Text + NameplateProfile + Palette 渲染为 Lumina/Dalamud SeString。
/// 按 Rune 遍历（避免拆分代理对），n &lt;= 96 栈分配，n &gt; 96 租用 ArrayPool，静态/动画分层缓存。
/// </summary>
public static class EffectRenderer
{
    private const int StackAllocLimit = 96;
    private const int MaxStaticCacheEntries = 512;

    private static readonly Dictionary<StaticKey, SeString> StaticCache = new();
    private static readonly Dictionary<(StaticKey Key, long Frame), SeString> AnimatedCache = new();
    private static long lastAnimatedFrame = -1;

    private readonly record struct StaticKey(
        string Text, int EffectId, ulong PaletteHash, int SpeedBucket, int EdgeBucket);

    /// <summary>
    /// 规范化 EffectId。P2 起 10 种特效全部实现，只把越界值降级为 Static。
    /// </summary>
    public static TextEffect NormalizeEffect(int effectId) => effectId switch
    {
        >= (int)TextEffect.Static and <= (int)TextEffect.Fade => (TextEffect)effectId,
        _ => TextEffect.Static,
    };

    public static bool IsAnimated(TextEffect effect)
        => effect is not TextEffect.Static and not TextEffect.Gradient;

    public static bool IsAnimated(NameplateProfile profile)
    {
        if (profile.EffectId < 0)
            profile.Migrate();

        return IsAnimated(NormalizeEffect(profile.EffectId));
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

        float speed = Math.Clamp(p.FlowSpeed, 0.1f, 5.0f);
        bool animated = IsAnimated(effect);
        int speedBucket = animated ? (int)MathF.Round(speed * 100f) : 0;
        int edgeBucket = (int)MathF.Round(Math.Clamp(p.EdgeStrength, 0f, 1f) * 100f);

        var key = new StaticKey(text, (int)effect, palette.ContentHash, speedBucket, edgeBucket);

        if (!animated)
        {
            if (StaticCache.TryGetValue(key, out var cachedStatic))
                return cachedStatic;

            var built = BuildCore(effect, text, n, speed, palette);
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

        var builtAnim = BuildCore(effect, text, n, speed, palette);
        AnimatedCache[animKey] = builtAnim;
        return builtAnim;
    }

    private static SeString BuildCore(TextEffect effect, string text, int n, float speed, Palette palette)
    {
        int[]? rented = null;
        Span<uint> fg = n <= StackAllocLimit
            ? stackalloc uint[n]
            : MemoryMarshal.Cast<int, uint>((rented = ArrayPool<int>.Shared.Rent(n * 2)).AsSpan(0, n));
        Span<uint> edge = n <= StackAllocLimit
            ? stackalloc uint[n]
            : MemoryMarshal.Cast<int, uint>(rented!.AsSpan(n, n));

        try
        {
            Compute(effect, n, speed, palette, fg, edge);
            return Emit(text, fg, edge);
        }
        finally
        {
            if (rented != null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static void Compute(
        TextEffect effect,
        int n,
        float speed,
        Palette palette,
        Span<uint> fg,
        Span<uint> edge)
    {
        double t = EffectClock.Seconds;
        int palLen = palette.Length;

        switch (effect)
        {
            case TextEffect.Static:
            {
                var c = palette.SampleAt(0.0, 0f, 0);
                fg.Fill(PaletteUtil.ToRgba(c));
                edge.Fill(PaletteUtil.ToRgba(c * 0.45f));
                break;
            }
            case TextEffect.Gradient:
            {
                for (int i = 0; i < n; i++)
                {
                    double pos = n <= 1 ? 0.0 : (double)i * (palLen - 1) / (n - 1);
                    var c = palette.SampleAtPosition(pos);
                    fg[i] = PaletteUtil.ToRgba(c);
                    edge[i] = PaletteUtil.ToRgba(c * 0.45f);
                }
                break;
            }
            case TextEffect.GradientWave:
            {
                for (int i = 0; i < n; i++)
                {
                    var c = palette.SampleAt(t, speed, i, 12f);
                    var e = palette.SampleAt(t, speed * 0.6f, i, 12f) * 0.45f;
                    fg[i] = PaletteUtil.ToRgba(c);
                    edge[i] = PaletteUtil.ToRgba(e);
                }
                break;
            }
            case TextEffect.GradientPulse:
            {
                var c = palette.SampleAt(t, speed, 0, 12f);
                fg.Fill(PaletteUtil.ToRgba(c));
                edge.Fill(PaletteUtil.ToRgba(c * 0.45f));
                break;
            }
            case TextEffect.Rainbow:
            {
                for (int i = 0; i < n; i++)
                {
                    double hue = i * 0.08 - t * speed * 0.15;
                    hue -= Math.Floor(hue);
                    var c = PaletteUtil.HsvToRgb((float)hue, 0.72f, 1.0f);
                    fg[i] = PaletteUtil.ToRgba(c);
                    edge[i] = PaletteUtil.ToRgba(c * 0.45f);
                }
                break;
            }
            case TextEffect.Aurora:
            {
                for (int i = 0; i < n; i++)
                {
                    var baseCol = palette.SampleAt(t, speed, i, 10f);
                    float mod = (float)(0.75 + 0.25 * Math.Sin(t * 1.2 + i * 0.5));
                    var c = baseCol * mod;
                    fg[i] = PaletteUtil.ToRgba(c);
                    edge[i] = PaletteUtil.ToRgba(c * 0.45f);
                }
                break;
            }
            case TextEffect.Neon:
            {
                // 主色拉高对比，描边提亮到接近白 —— 模仿霓虹灯管
                var baseCol = palette.SampleAt(t, speed, 0, 6f);
                var neon = Vector3.Clamp(baseCol * 1.25f, Vector3.Zero, Vector3.One);
                var glow = Vector3.Lerp(neon * 1.35f, Vector3.One, 0.4f);
                fg.Fill(PaletteUtil.ToRgba(neon));
                edge.Fill(PaletteUtil.ToRgba(Vector3.Clamp(glow, Vector3.Zero, Vector3.One)));
                break;
            }
            case TextEffect.Fire:
            {
                // 负相位 = 反向流动（视觉上向上窜）
                for (int i = 0; i < n; i++)
                {
                    var c = palette.SampleAt(-t, speed, i * 3, 10f);
                    fg[i] = PaletteUtil.ToRgba(c);
                    edge[i] = PaletteUtil.ToRgba(c * 0.45f);
                }
                break;
            }
            case TextEffect.Ice:
            {
                // 慢速流动 + 描边亮度低频闪烁（不用 alpha，名牌不支持）
                for (int i = 0; i < n; i++)
                {
                    var c = palette.SampleAt(t, speed * 0.4f, i, 6f);
                    float flick = 0.85f + 0.15f * MathF.Sin((float)(t * 2.0 + i));
                    fg[i] = PaletteUtil.ToRgba(c);
                    edge[i] = PaletteUtil.ToRgba(
                        Vector3.Clamp(Vector3.Lerp(c, Vector3.One, 0.6f) * flick, Vector3.Zero, Vector3.One));
                }
                break;
            }
            case TextEffect.Fade:
            {
                // 整段明暗呼吸，用颜色亮度而不是 alpha
                float breath = 0.55f + 0.45f * MathF.Sin((float)(t * 2.0));
                var c = palette.SampleAt(t, speed, 0, 8f) * breath;
                fg.Fill(PaletteUtil.ToRgba(c));
                edge.Fill(PaletteUtil.ToRgba(c * 0.45f));
                break;
            }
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
