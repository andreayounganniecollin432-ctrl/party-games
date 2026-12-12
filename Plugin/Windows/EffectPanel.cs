using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using NameplateSync.Effects;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Windows;

/// <summary>
/// 「名称与颜色」里的特效面板：卡片式实时特效预览 + 卡片式配色预设 + 色盘 + 粒子选择。
/// 去掉独立预览条，每张特效卡片自带 32 点实时动态色带（随 EffectClock 流动）。
/// </summary>
public static class EffectPanel
{
    private const int PreviewStripSamples = 32;

    private static readonly string[] EffectNames =
    [
        "纯色",
        "渐变（静态）",
        "波浪流光",
        "呼吸脉冲",
        "彩虹循环",
        "极光",
        "霓虹",
        "火焰",
        "冰晶",
        "淡入淡出",
    ];

    private static readonly string[] ParticleNames =
    [
        "无",
        "星光",
        "光尘",
        "萤火虫",
        "泡泡",
        "樱花瓣",
        "雪花",
        "余烬",
        "星环",
        "光晕",
    ];

    private static readonly string[] FillModeNames =
    [
        "炫彩",
        "固定颜色",
    ];

    private static readonly string[] EdgeModeNames =
    [
        "跟随主色",
        "固定颜色",
        "独立炫彩",
    ];

    /// <summary>
    /// 计算当前配置在「配色预设」下拉框中的索引（0 表示无预设，1..N 对应 AllVariants）。
    /// </summary>
    public static int GetPresetComboIndex(NameplateProfile p)
    {
        var variants = PalettePresets.AllVariants;
        var paletteId = p.PaletteId?.Trim();
        for (int i = 0; i < variants.Count; i++)
        {
            if (string.Equals(variants[i].BaseId, paletteId, StringComparison.OrdinalIgnoreCase)
                && (int)variants[i].DefaultEffect == p.EffectId)
            {
                return i + 1;
            }
        }
        return 0;
    }

    /// <summary>
    /// 应用「配色预设」选择；索引 0 为关闭预设，索引 > 0 写入预设与默认特效并清除自定义色盘。
    /// </summary>
    public static void ApplyPresetSelection(NameplateProfile p, int comboIndex)
    {
        if (comboIndex <= 0)
        {
            ClearPreset(p);
            return;
        }

        var variants = PalettePresets.AllVariants;
        if (comboIndex - 1 >= variants.Count)
            return;

        var chosen = variants[comboIndex - 1];
        p.PaletteId = chosen.BaseId;
        p.EffectId = (int)chosen.DefaultEffect;
        p.CustomPaletteHexes = null;
    }

    /// <summary>
    /// 关闭预设与自定义色盘，回落到双色渐变（保留当前字体特效）。
    /// </summary>
    public static void ClearPreset(NameplateProfile p)
    {
        p.PaletteId = null;
        p.CustomPaletteHexes = null;
    }

    /// <summary>
    /// 切换到自定义色盘模式：清除预设绑定并写入起止两色的初始色节点。
    /// </summary>
    public static void EnableCustomPalette(NameplateProfile p)
    {
        p.PaletteId = null;
        p.CustomPaletteHexes =
        [
            $"{p.StartColorHex}@0",
            $"{p.EndColorHex}@100",
        ];
    }

    public static void Draw(NameplateProfile p)
    {
        if (p.EffectId < 0)
            p.Migrate();

        ImGui.Spacing();

        // ---------------------------------------------------------- 1. 字体特效（卡片式实时色带）
        ImGui.TextUnformatted("字体特效");
        ImGui.SameLine();
        var resolved = PalettePresets.Resolve(p);
        ImGui.TextDisabled($"（当前色带：{resolved.Name}）");

        DrawEffectCards(p);

        ImGui.Spacing();

        // 速度 + 主色/描边 紧凑参数区
        var speed = p.FlowSpeed;
        ImGui.SetNextItemWidth(MathF.Min(220f, MathF.Max(120f, ImGui.GetContentRegionAvail().X * 0.55f)));
        if (ImGui.SliderFloat("流动速度", ref speed, 0.2f, 3.0f, "%.1fx"))
            p.FlowSpeed = speed;

        DrawFillAndEdgeControls(p);

        // ---------------------------------------------------------- 2. 配色预设（卡片式色块网格）
        ImGui.Separator();
        ImGui.TextUnformatted("配色预设");
        if (!string.IsNullOrWhiteSpace(p.PaletteId))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("恢复两色"))
                ClearPreset(p);
        }

        DrawPresetCards(p);

        // ---------------------------------------------------------- 3. 色盘 / 色节点
        ImGui.Separator();
        DrawColourStops(p);

        // ---------------------------------------------------------- 4. 粒子
        ImGui.Separator();
        DrawParticleControls(p);
    }

    // ---------------------------------------------------------------- 特效卡片网格（带 32 点实时动态色带）

    private static void DrawEffectCards(NameplateProfile p)
    {
        int currentEffect = (int)EffectRenderer.NormalizeEffect(p.EffectId);
        float availW = MathF.Max(220f, ImGui.GetContentRegionAvail().X);
        int cols = availW >= 500f ? 3 : 2;
        const float gap = 6f;
        float cardW = MathF.Floor((availW - gap * (cols - 1)) / cols);
        float cardH = ImGui.GetTextLineHeight() + 24f;
        float speed = float.IsFinite(p.FlowSpeed) ? Math.Clamp(p.FlowSpeed, 0.2f, 3.0f) : 1.0f;

        var dl = ImGui.GetWindowDrawList();

        for (int i = 0; i < EffectNames.Length; i++)
        {
            if (i % cols != 0)
                ImGui.SameLine(0f, gap);

            var effect = (TextEffect)i;
            bool selected = currentEffect == i;

            var pos = ImGui.GetCursorScreenPos();
            var size = new Vector2(cardW, cardH);

            ImGui.PushID($"fx_{i}");
            bool clicked = ImGui.InvisibleButton("##card", size);
            bool hovered = ImGui.IsItemHovered();
            ImGui.PopID();

            if (clicked)
                p.EffectId = i;

            uint bgCol = selected
                ? 0x664A2C5Cu
                : (hovered ? 0x4D363848u : 0x381E2028u);
            uint borderCol = selected
                ? 0xFFFFB0E8u
                : (hovered ? 0x99CCCCCCu : 0x44FFFFFFu);
            float borderThick = selected ? 2.0f : 1.0f;

            var max = pos + size;
            dl.AddRectFilled(pos, max, bgCol, 5f);
            dl.AddRect(pos, max, borderCol, 5f, 0, borderThick);

            // 顶部标题
            const float padX = 7f;
            const float padTop = 4f;
            uint textCol = selected ? 0xFFFFFFFF : 0xDCE8ECF5;
            string label = selected ? $"● {EffectNames[i]}" : EffectNames[i];
            dl.AddText(pos + new Vector2(padX, padTop), textCol, label);

            // 底部 32 点实时动态渐变色带
            var cardPalette = PalettePresets.ResolveForEffect(p, effect);
            float stripTop = pos.Y + ImGui.GetTextLineHeight() + 7f;
            float stripBot = max.Y - 5f;
            float stripLeft = pos.X + padX;
            float stripRight = max.X - padX;
            DrawLiveEffectStrip(dl, stripLeft, stripTop, stripRight, stripBot, effect, speed, cardPalette);
        }
    }

    private static void DrawLiveEffectStrip(
        ImDrawListPtr dl,
        float x0,
        float y0,
        float x1,
        float y1,
        TextEffect effect,
        float speed,
        Palette palette)
    {
        float w = x1 - x0;
        if (w <= 2f || y1 <= y0)
            return;

        float segW = w / PreviewStripSamples;
        for (int s = 0; s < PreviewStripSamples; s++)
        {
            float sx0 = x0 + segW * s;
            float sx1 = s == PreviewStripSamples - 1 ? x1 : (x0 + segW * (s + 1) + 0.5f);
            var rgb = EffectRenderer.SampleEffectColor(effect, s, PreviewStripSamples, speed, palette);
            dl.AddRectFilled(new Vector2(sx0, y0), new Vector2(sx1, y1), ToImColor(rgb, 1.0f));
        }

        dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), 0x44FFFFFF, 2f, 0, 1f);
    }

    // ---------------------------------------------------------------- 配色预设卡片网格

    private static void DrawPresetCards(NameplateProfile p)
    {
        var presets = PalettePresets.All;
        int totalCards = presets.Count + 1; // 第 0 张为「两色自选（无预设）」

        float availW = MathF.Max(220f, ImGui.GetContentRegionAvail().X);
        int cols = availW >= 520f ? 4 : 3;
        const float gap = 6f;
        float cardW = MathF.Floor((availW - gap * (cols - 1)) / cols);
        float cardH = ImGui.GetTextLineHeight() + 20f;

        var dl = ImGui.GetWindowDrawList();
        bool hasCustomStops = p.CustomPaletteHexes is { Length: > 0 };
        bool noPresetSelected = !hasCustomStops && string.IsNullOrWhiteSpace(p.PaletteId);

        var startRgb = ColorHelper.HexToVector3(string.IsNullOrWhiteSpace(p.StartColorHex) ? "#FF9EBB" : p.StartColorHex);
        var endRgb = ColorHelper.HexToVector3(string.IsNullOrWhiteSpace(p.EndColorHex) ? "#9ED8FF" : p.EndColorHex);

        for (int i = 0; i < totalCards; i++)
        {
            if (i % cols != 0)
                ImGui.SameLine(0f, gap);

            bool isTwoColorCard = i == 0;
            PalettePresets.PresetInfo? preset = isTwoColorCard ? null : presets[i - 1];
            bool selected = isTwoColorCard
                ? noPresetSelected
                : (!hasCustomStops && string.Equals(p.PaletteId?.Trim(), preset!.Id, StringComparison.OrdinalIgnoreCase));

            var pos = ImGui.GetCursorScreenPos();
            var size = new Vector2(cardW, cardH);

            ImGui.PushID($"preset_{i}");
            bool clicked = ImGui.InvisibleButton("##pcard", size);
            bool hovered = ImGui.IsItemHovered();
            ImGui.PopID();

            if (clicked)
            {
                if (isTwoColorCard)
                {
                    ClearPreset(p);
                }
                else
                {
                    p.PaletteId = preset!.Id;
                    p.CustomPaletteHexes = null;
                    if (p.EffectId == (int)TextEffect.Static)
                        p.EffectId = (int)TextEffect.GradientWave;
                }
            }

            uint bgCol = selected
                ? 0x664A2C5Cu
                : (hovered ? 0x4D363848u : 0x381E2028u);
            uint borderCol = selected
                ? 0xFFFFB0E8u
                : (hovered ? 0x99CCCCCCu : 0x44FFFFFFu);
            float borderThick = selected ? 2.0f : 1.0f;

            var max = pos + size;
            dl.AddRectFilled(pos, max, bgCol, 5f);
            dl.AddRect(pos, max, borderCol, 5f, 0, borderThick);

            const float padX = 6f;
            const float padTop = 3f;
            string title = isTwoColorCard ? "两色自选" : preset!.Style;
            uint textCol = selected ? 0xFFFFFFFF : 0xDCE8ECF5;
            dl.AddText(pos + new Vector2(padX, padTop), textCol, title);

            if (hovered && !isTwoColorCard)
                ImGui.SetTooltip($"{preset!.DisplayName}（{preset.Style}）");

            float stripTop = pos.Y + ImGui.GetTextLineHeight() + 5f;
            float stripBot = max.Y - 4f;
            float stripLeft = pos.X + padX;
            float stripRight = max.X - padX;

            if (isTwoColorCard)
                DrawTwoColorStrip(dl, stripLeft, stripTop, stripRight, stripBot, startRgb, endRgb);
            else
                DrawPaletteStrip(dl, stripLeft, stripTop, stripRight, stripBot, preset!.Palette);
        }
    }

    private static void DrawPaletteStrip(
        ImDrawListPtr dl,
        float x0,
        float y0,
        float x1,
        float y1,
        Palette palette)
    {
        float w = x1 - x0;
        if (w <= 2f || y1 <= y0)
            return;

        float segW = w / PreviewStripSamples;
        int maxIdx = Math.Max(1, palette.Length - 1);
        for (int s = 0; s < PreviewStripSamples; s++)
        {
            float sx0 = x0 + segW * s;
            float sx1 = s == PreviewStripSamples - 1 ? x1 : (x0 + segW * (s + 1) + 0.5f);
            double pos = (double)s * maxIdx / (PreviewStripSamples - 1);
            var rgb = palette.SampleAtPosition(pos);
            dl.AddRectFilled(new Vector2(sx0, y0), new Vector2(sx1, y1), ToImColor(rgb, 1.0f));
        }

        dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), 0x44FFFFFF, 2f, 0, 1f);
    }

    private static void DrawTwoColorStrip(
        ImDrawListPtr dl,
        float x0,
        float y0,
        float x1,
        float y1,
        Vector3 startRgb,
        Vector3 endRgb)
    {
        float w = x1 - x0;
        if (w <= 2f || y1 <= y0)
            return;

        float segW = w / PreviewStripSamples;
        for (int s = 0; s < PreviewStripSamples; s++)
        {
            float sx0 = x0 + segW * s;
            float sx1 = s == PreviewStripSamples - 1 ? x1 : (x0 + segW * (s + 1) + 0.5f);
            float t = s / (float)(PreviewStripSamples - 1);
            var rgb = Vector3.Lerp(startRgb, endRgb, t);
            dl.AddRectFilled(new Vector2(sx0, y0), new Vector2(sx1, y1), ToImColor(rgb, 1.0f));
        }

        dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), 0x44FFFFFF, 2f, 0, 1f);
    }

    // ---------------------------------------------------------------- 色节点

    private static void DrawColourStops(NameplateProfile p)
    {
        var stops = p.CustomPaletteHexes;

        if (stops == null || stops.Length == 0)
        {
            ImGui.TextUnformatted("颜色");
            ImGui.SameLine();
            if (ImGui.SmallButton("自定义多色盘"))
                EnableCustomPalette(p);

            ImGui.SameLine();
            ImGui.TextDisabled(string.IsNullOrWhiteSpace(p.PaletteId)
                ? "（当前两色生效）"
                : "（当前用预设，切回两色后生效）");

            float halfW = MathF.Max(100f, (ImGui.GetContentRegionAvail().X - 16f) * 0.5f - 48f);

            var startCol = ColorHelper.HexToVector3(p.StartColorHex);
            ImGui.SetNextItemWidth(halfW);
            if (ImGui.ColorEdit3("起始色", ref startCol))
                p.StartColorHex = ColorHelper.Vector3ToHex(startCol);

            ImGui.SameLine();
            var endCol = ColorHelper.HexToVector3(p.EndColorHex);
            ImGui.SetNextItemWidth(halfW);
            if (ImGui.ColorEdit3("结束色", ref endCol))
                p.EndColorHex = ColorHelper.Vector3ToHex(endCol);

            return;
        }

        ImGui.TextUnformatted($"自定义色节点（{stops.Length}/8）");
        ImGui.SameLine();
        if (ImGui.SmallButton("改用两色模式"))
        {
            ClearPreset(p);
            return;
        }

        var list = new List<string>(stops);
        int? removeAt = null;

        for (int i = 0; i < list.Count; i++)
        {
            var (hex, pos) = ParseStop(list[i], i, list.Count);

            ImGui.PushID(i);

            var col = ColorHelper.HexToVector3(hex);
            if (ImGui.ColorEdit3("##col", ref col, ImGuiColorEditFlags.NoInputs))
                hex = ColorHelper.Vector3ToHex(col);

            ImGui.SameLine();
            ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - 58f));
            if (ImGui.SliderFloat("##pos", ref pos, 0f, 1f, "%.0f%%"))
                pos = Math.Clamp(pos, 0f, 1f);

            ImGui.SameLine();
            if (ImGui.SmallButton("删除") && list.Count > 2)
                removeAt = i;

            ImGui.PopID();

            list[i] = $"{hex}@{MathF.Round(pos * 100f):0}";
        }

        if (removeAt.HasValue)
            list.RemoveAt(removeAt.Value);

        if (list.Count < 8 && ImGui.SmallButton("+ 添加色节点"))
            list.Add($"#FFFFFF@{MathF.Round(50f):0}");

        ImGui.SameLine();
        if (ImGui.SmallButton("彩虹色盘"))
        {
            p.PaletteId = null;
            list.Clear();
            for (int i = 0; i < 7; i++)
            {
                var rgb = PaletteUtil.HsvToRgb(i / 7f, 0.72f, 1f);
                list.Add($"{ColorHelper.Vector3ToHex(rgb)}@{MathF.Round(i / 6f * 100f):0}");
            }
        }

        p.CustomPaletteHexes = list.ToArray();
    }

    private static (string Hex, float Pos) ParseStop(string raw, int index, int total)
    {
        var at = raw.LastIndexOf('@');
        var hex = at > 0 ? raw[..at] : raw;
        if (!hex.StartsWith('#')) hex = "#" + hex;
        if (hex.Length != 7) hex = "#FFFFFF";

        float pos;
        if (at > 0 && float.TryParse(raw[(at + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            pos = Math.Clamp(v / 100f, 0f, 1f);
        else
            pos = index / (float)Math.Max(1, total - 1);

        return (hex, pos);
    }

    // ---------------------------------------------------------------- 主色与描边模式（紧凑两列）

    private static void DrawFillAndEdgeControls(NameplateProfile p)
    {
        float colW = MathF.Max(100f, (ImGui.GetContentRegionAvail().X - 16f) * 0.5f - 40f);

        int fillMode = EffectRenderer.NormalizeFillMode(p.FillMode);
        ImGui.SetNextItemWidth(colW);
        if (ImGui.Combo("主色", ref fillMode, FillModeNames, FillModeNames.Length))
            p.FillMode = fillMode;

        ImGui.SameLine();
        int edgeMode = EffectRenderer.NormalizeEdgeMode(p.EdgeMode);
        ImGui.SetNextItemWidth(colW);
        if (ImGui.Combo("描边", ref edgeMode, EdgeModeNames, EdgeModeNames.Length))
            p.EdgeMode = edgeMode;

        if (fillMode == 1)
        {
            var fillHex = EffectRenderer.NormalizeHexOrDefault(p.FillColorHex, "#FFFFFF");
            var fillCol = ColorHelper.HexToVector3(fillHex);
            ImGui.SetNextItemWidth(colW);
            if (ImGui.ColorEdit3("固定主色", ref fillCol))
                p.FillColorHex = ColorHelper.Vector3ToHex(fillCol);
        }

        if (edgeMode == 1)
        {
            if (fillMode == 1)
                ImGui.SameLine();
            var edgeHex = EffectRenderer.NormalizeHexOrDefault(p.EdgeColorHex, "#3A1C2E");
            var edgeCol = ColorHelper.HexToVector3(edgeHex);
            ImGui.SetNextItemWidth(colW);
            if (ImGui.ColorEdit3("固定描边", ref edgeCol))
                p.EdgeColorHex = ColorHelper.Vector3ToHex(edgeCol);
        }

        if (edgeMode != 2)
        {
            var edgeIntensity = EffectRenderer.NormalizeEdgeIntensity(p.EdgeIntensity);
            ImGui.SetNextItemWidth(MathF.Min(220f, MathF.Max(120f, ImGui.GetContentRegionAvail().X * 0.55f)));
            if (ImGui.SliderFloat("描边强度", ref edgeIntensity, 0.2f, 1.5f, "%.2fx"))
                p.EdgeIntensity = Math.Clamp(edgeIntensity, 0.2f, 1.5f);
        }
    }

    // ---------------------------------------------------------------- 粒子设置（紧凑布局）

    private static void DrawParticleControls(NameplateProfile p)
    {
        float colW = MathF.Max(100f, (ImGui.GetContentRegionAvail().X - 16f) * 0.5f - 48f);

        int kind = Math.Clamp(p.ParticleKindId, 0, ParticleNames.Length - 1);
        ImGui.SetNextItemWidth(colW);
        if (ImGui.Combo("粒子特效", ref kind, ParticleNames, ParticleNames.Length))
            p.ParticleKindId = kind;

        if (p.ParticleKindId > 0)
        {
            ImGui.SameLine();
            var follow = p.ParticleFollowPalette;
            if (ImGui.Checkbox("颜色跟随色带", ref follow))
                p.ParticleFollowPalette = follow;

            var count = p.SparkleCount;
            ImGui.SetNextItemWidth(colW);
            if (ImGui.SliderInt("粒子数量", ref count, 4, 24))
                p.SparkleCount = count;

            ImGui.SameLine();
            var scale = p.ParticleScale;
            ImGui.SetNextItemWidth(colW);
            if (ImGui.SliderFloat("粒子大小", ref scale, 0.5f, 2.0f, "%.1fx"))
                p.ParticleScale = scale;
        }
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
