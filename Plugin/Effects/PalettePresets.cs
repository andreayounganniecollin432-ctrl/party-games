using System;
using System.Collections.Generic;
using System.Numerics;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Effects;

/// <summary>
/// 预设色带集合（对应施工单 §6.3，涵盖 14 套预设及 Wave / Pulse 变体，含必需的 10 套）。
/// </summary>
public static class PalettePresets
{
    public sealed record PresetInfo(string Id, string DisplayName, string Style, Palette Palette);
    public sealed record PresetVariant(string VariantId, string DisplayName, string BaseId, TextEffect DefaultEffect, Palette Palette);

    private static readonly Dictionary<string, Palette> ById = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(byte Mode, string StartHex, string EndHex), Palette> TwoColourCache = new();
    private static readonly Dictionary<ulong, (string[] Snapshot, Palette Palette)> CustomCache = new();

    public static IReadOnlyList<PresetInfo> All { get; }
    public static IReadOnlyList<PresetVariant> AllVariants { get; }

    static PalettePresets()
    {
        var list = new List<PresetInfo>
        {
            new("pride", "Pride Rainbow", "全色相循环",
                WithName(PaletteUtil.BuildRainbow(Palette.DefaultSteps, 0.85f, 1.0f), "Pride Rainbow")),

            new("pastel", "Pastel Rainbow", "淡彩",
                WithName(PaletteUtil.BuildRainbow(Palette.DefaultSteps, 0.42f, 1.0f), "Pastel Rainbow")),

            new("dark_rainbow", "Dark Rainbow", "暗色彩虹",
                WithName(PaletteUtil.BuildRainbow(Palette.DefaultSteps, 0.85f, 0.55f), "Dark Rainbow")),

            new("cherry", "Cherry Blossom", "粉紫花",
                FromHexLoop("Cherry Blossom", "#FFB7D5", "#FF7EB9", "#D88CFF", "#FFE6F2")),

            new("golden", "Golden", "鎏金",
                FromHexLoop("Golden", "#FFF2B2", "#FFD166", "#E69F00", "#FFBC42")),

            new("bw", "Black & White", "银白",
                TwoColourNamed("Black & White", "#F5F7FA", "#2B2E38")),

            new("nonbinary", "Non-binary", "黄白紫黑",
                FromHexLoop("Non-binary", "#FCF434", "#FFFFFF", "#9C59D1", "#2C2C2C")),

            new("trans", "Transgender", "蓝粉白",
                FromHexLoop("Transgender", "#5BCEFA", "#F5A9B8", "#FFFFFF", "#F5A9B8")),

            new("black_red", "Black & Red", "黑红",
                TwoColourNamed("Black & Red", "#1E1E24", "#E62E45")),

            new("black_blue", "Black & Blue", "黑蓝",
                TwoColourNamed("Black & Blue", "#161B26", "#3B82F6")),

            new("aurora", "Aurora Borealis", "极光",
                FromHexLoop("Aurora Borealis", "#5CE1E6", "#4ADE80", "#A855F7")),

            new("sunset", "Sunset Glow", "晚霞",
                FromHexLoop("Sunset Glow", "#FF5E62", "#FF9966", "#FFD166", "#C084FC")),

            new("bi", "Bisexual", "粉紫蓝",
                FromHexLoop("Bisexual", "#D60270", "#9B4F96", "#0038A8")),

            new("ace", "Asexual", "黑灰白紫",
                FromHexLoop("Asexual", "#1F1F24", "#A3A3A3", "#FFFFFF", "#800080")),
        };

        var variants = new List<PresetVariant>(list.Count * 2);
        foreach (var item in list)
        {
            ById[item.Id] = item.Palette;
            ById[$"{item.Id}_wave"] = item.Palette;
            ById[$"{item.Id}_pulse"] = item.Palette;

            variants.Add(new PresetVariant($"{item.Id}_wave", $"{item.DisplayName} (Wave)", item.Id, TextEffect.GradientWave, item.Palette));
            variants.Add(new PresetVariant($"{item.Id}_pulse", $"{item.DisplayName} (Pulse)", item.Id, TextEffect.GradientPulse, item.Palette));
        }

        All = list;
        AllVariants = variants;
    }

    public static bool TryGet(string? id, out Palette palette)
    {
        if (!string.IsNullOrWhiteSpace(id) && ById.TryGetValue(id.Trim(), out var found))
        {
            palette = found;
            return true;
        }
        palette = null!;
        return false;
    }

    /// <summary>
    /// 按 Profile 解析当前生效的色带（优先级：CustomPaletteHexes > PaletteId > Start/End 两色）。
    /// 带轻量缓存，避免每帧重复生成 byte[64,3]。
    /// </summary>
    public static Palette Resolve(NameplateProfile profile)
    {
        if (profile.EffectId < 0)
            profile.Migrate();

        return ResolveForEffect(profile, EffectRenderer.NormalizeEffect(profile.EffectId));
    }

    /// <summary>
    /// 按指定特效解析色带（供特效卡片预览使用：即使当前选中「纯色」，其他渐变/动态卡片也能展示两色效果）。
    /// </summary>
    public static Palette ResolveForEffect(NameplateProfile profile, TextEffect effect)
    {
        if (profile.EffectId < 0)
            profile.Migrate();

        if (profile.CustomPaletteHexes is { Length: > 0 } custom)
        {
            if (TryGetCachedCustom(custom, out var cachedCustom))
                return cachedCustom;

            var stops = new List<ColourStop>(custom.Length);
            for (int i = 0; i < custom.Length; i++)
                stops.Add(PaletteUtil.DecodeStop(custom[i], i, custom.Length));

            var built = Palette.FromStops(stops, Palette.DefaultSteps, "Custom");
            StoreCachedCustom(custom, built);
            return built;
        }

        if (!string.IsNullOrWhiteSpace(profile.PaletteId) && TryGet(profile.PaletteId, out var preset))
            return preset;

        string startHex = string.IsNullOrWhiteSpace(profile.StartColorHex) ? "#FF9EBB" : profile.StartColorHex;
        string endHex = string.IsNullOrWhiteSpace(profile.EndColorHex) ? "#9ED8FF" : profile.EndColorHex;

        byte mode = effect switch
        {
            TextEffect.Static => 0,
            TextEffect.Gradient => 1,
            _ => 2,
        };

        var key = (mode, startHex, endHex);
        if (TwoColourCache.TryGetValue(key, out var cachedTwo))
            return cachedTwo;

        var startRgb = ColorHelper.HexToVector3(startHex);
        var endRgb = ColorHelper.HexToVector3(endHex);

        Palette two = mode switch
        {
            0 => PaletteUtil.BuildFromStops([new(0f, startRgb), new(1f, startRgb)], Palette.DefaultSteps, "Solid"),
            1 => PaletteUtil.BuildFromStops([new(0f, startRgb), new(1f, endRgb)], Palette.DefaultSteps, "TwoColourLinear"),
            _ => PaletteUtil.BuildTwoColour(startRgb, endRgb, Palette.DefaultSteps),
        };

        if (TwoColourCache.Count >= 256)
            TwoColourCache.Clear();
        TwoColourCache[key] = two;
        return two;
    }

    private static Palette WithName(Palette palette, string name)
        => new(name, palette.Colours);

    private static Palette TwoColourNamed(string name, string hexA, string hexB)
    {
        var basePalette = PaletteUtil.BuildTwoColour(
            ColorHelper.HexToVector3(hexA),
            ColorHelper.HexToVector3(hexB),
            Palette.DefaultSteps);
        return new Palette(name, basePalette.Colours);
    }

    private static Palette FromHexLoop(string name, params string[] hexes)
    {
        var stops = new ColourStop[hexes.Length];
        for (int i = 0; i < hexes.Length; i++)
            stops[i] = new ColourStop(i / (float)hexes.Length, ColorHelper.HexToVector3(hexes[i]));
        return PaletteUtil.BuildFromStops(stops, Palette.DefaultSteps, name);
    }

    private static ulong HashStrings(string[] items)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong h = offsetBasis;
        h ^= (uint)items.Length;
        h *= prime;

        for (int i = 0; i < items.Length; i++)
        {
            var s = items[i] ?? string.Empty;
            h ^= (uint)s.Length;
            h *= prime;
            for (int j = 0; j < s.Length; j++)
            {
                h ^= s[j];
                h *= prime;
            }
        }
        return h;
    }

    private static bool TryGetCachedCustom(string[] items, out Palette palette)
    {
        ulong hash = HashStrings(items);
        if (CustomCache.TryGetValue(hash, out var entry) && entry.Snapshot.Length == items.Length)
        {
            bool eq = true;
            for (int i = 0; i < items.Length; i++)
            {
                if (!string.Equals(entry.Snapshot[i], items[i], StringComparison.Ordinal))
                {
                    eq = false;
                    break;
                }
            }
            if (eq)
            {
                palette = entry.Palette;
                return true;
            }
        }
        palette = null!;
        return false;
    }

    private static void StoreCachedCustom(string[] items, Palette palette)
    {
        if (CustomCache.Count >= 128)
            CustomCache.Clear();

        var snapshot = new string[items.Length];
        Array.Copy(items, snapshot, items.Length);
        CustomCache[HashStrings(snapshot)] = (snapshot, palette);
    }
}
