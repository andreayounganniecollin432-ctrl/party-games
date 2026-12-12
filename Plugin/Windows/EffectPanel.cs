using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Utility;
using NameplateSync.Effects;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Windows;

/// <summary>
/// 「名称与颜色」里的特效面板：
/// 顶部紧凑单行实时预览 + 独立的「字体颜色」与「字体描边」两大人机分区 + 粒子选择。
/// </summary>
public static class EffectPanel
{
    private const int PreviewStripSamples = 32;

    // 区块标题区分色：字体颜色用青蓝主色调，字体描边用紫粉描边色调
    private static readonly Vector4 FillHeaderTextCol = new(0.55f, 0.88f, 1.0f, 1.0f);
    private static readonly Vector4 FillHeaderBgCol = new(0.14f, 0.24f, 0.34f, 0.72f);
    private static readonly Vector4 FillHeaderHoverCol = new(0.18f, 0.32f, 0.45f, 0.85f);

    private static readonly Vector4 EdgeHeaderTextCol = new(1.0f, 0.72f, 0.90f, 1.0f);
    private static readonly Vector4 EdgeHeaderBgCol = new(0.30f, 0.16f, 0.28f, 0.72f);
    private static readonly Vector4 EdgeHeaderHoverCol = new(0.40f, 0.22f, 0.38f, 0.85f);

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

        var palette = PalettePresets.Resolve(p);

        // 紧凑单行实时预览（一行文字，不占大块面积）
        DrawCompactPreview(p, palette);

        ImGui.Spacing();

        // ---------------------------------------------------------- 区块一：字体颜色（仅控制主色 Fill）
        DrawFontColorSection(p, palette);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // ---------------------------------------------------------- 区块二：字体描边（仅控制描边 Edge）
        DrawFontEdgeSection(p, palette);

        ImGui.Spacing();
        ImGui.Separator();

        // ---------------------------------------------------------- 粒子特效
        DrawParticleControls(p);
    }

    // ---------------------------------------------------------------- 紧凑单行实时预览

    private static void DrawCompactPreview(NameplateProfile p, Palette palette)
    {
        var rawText = string.IsNullOrWhiteSpace(p.CustomName) ? "名牌效果预览" : p.CustomName;
        var previewText = TruncatePreviewRunes(rawText, 16);
        var se = EffectRenderer.Build(previewText, p, palette);

        var start = ImGui.GetCursorScreenPos();
        float width = MathF.Max(140f, ImGui.GetContentRegionAvail().X);
        float height = ImGui.GetTextLineHeight() + 10f;

        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(start, start + new Vector2(width, height), 0x44000000u, 5f);
        dl.AddRect(start, start + new Vector2(width, height), 0x33FFFFFFu, 5f, 0, 1f);

        ImGui.SetCursorScreenPos(start + new Vector2(8f, 4f));
        ImGui.TextDisabled("预览:");
        ImGui.SameLine(0f, 8f);

        var style = new SeStringDrawParams
        {
            Color = 0xFFFFFFFFu,
            Font = UiBuilder.DefaultFont,
            FontSize = UiBuilder.DefaultFontSizePx * 1.05f,
            WrapWidth = float.MaxValue,
            EdgeStrength = p.EdgeStrength,
            Edge = true,
        };
        ImGuiHelpers.SeStringWrapped(se.Encode(), style);

        // 推进光标到预览条下方，避免重叠
        ImGui.SetCursorScreenPos(start + new Vector2(0f, height + 2f));
        ImGui.Dummy(Vector2.Zero);
    }

    private static string TruncatePreviewRunes(string text, int maxRunes)
    {
        int count = 0;
        int utf16Len = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            count++;
            if (count > maxRunes)
                return text[..utf16Len] + "…";
            utf16Len += rune.Utf16SequenceLength;
        }
        return text;
    }

    // ---------------------------------------------------------------- 区块一：字体颜色（仅控制 Fill）

    private static void DrawFontColorSection(NameplateProfile p, Palette resolved)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, FillHeaderTextCol);
        ImGui.PushStyleColor(ImGuiCol.Header, FillHeaderBgCol);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, FillHeaderHoverCol);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, FillHeaderHoverCol);
        bool open = ImGui.CollapsingHeader("字体颜色（主色）###FontColorSection", ImGuiTreeNodeFlags.DefaultOpen);
        ImGui.PopStyleColor(4);

        if (!open)
            return;

        ImGui.PushID("FontColorSection");
        ImGui.Indent(4f);

        int fillMode = EffectRenderer.NormalizeFillMode(p.FillMode);
        ImGui.TextDisabled("模式：");
        ImGui.SameLine();
        if (ImGui.RadioButton("炫彩流动", fillMode == 0))
            p.FillMode = 0;
        ImGui.SameLine();
        if (ImGui.RadioButton("固定颜色", fillMode == 1))
            p.FillMode = 1;

        fillMode = EffectRenderer.NormalizeFillMode(p.FillMode);

        if (fillMode == 1)
        {
            var fillHex = EffectRenderer.NormalizeHexOrDefault(p.FillColorHex, "#FFFFFF");
            var fillCol = ColorHelper.HexToVector3(fillHex);
            ImGui.SetNextItemWidth(MathF.Min(240f, MathF.Max(140f, ImGui.GetContentRegionAvail().X * 0.6f)));
            if (ImGui.ColorEdit3("主色颜色", ref fillCol))
                p.FillColorHex = ColorHelper.Vector3ToHex(fillCol);
        }
        else
        {
            DrawPaletteAndEffectControls(p, resolved);
        }

        ImGui.Unindent(4f);
        ImGui.PopID();
    }

    // ---------------------------------------------------------------- 区块二：字体描边（仅控制 Edge）

    private static void DrawFontEdgeSection(NameplateProfile p, Palette resolved)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, EdgeHeaderTextCol);
        ImGui.PushStyleColor(ImGuiCol.Header, EdgeHeaderBgCol);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, EdgeHeaderHoverCol);
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, EdgeHeaderHoverCol);
        bool open = ImGui.CollapsingHeader("字体描边###FontEdgeSection", ImGuiTreeNodeFlags.DefaultOpen);
        ImGui.PopStyleColor(4);

        if (!open)
            return;

        ImGui.PushID("FontEdgeSection");
        ImGui.Indent(4f);

        // 顶部总开关
        bool edgeEnabled = p.EdgeEnabled;
        if (ImGui.Checkbox("启用描边", ref edgeEnabled))
            p.EdgeEnabled = edgeEnabled;

        if (!p.EdgeEnabled)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("（已关闭：描边色与主色一致，视觉隐形）");
        }

        // 关闭时禁用下方所有描边控件
        ImGui.BeginDisabled(!p.EdgeEnabled);

        int edgeMode = EffectRenderer.NormalizeEdgeMode(p.EdgeMode);
        ImGui.TextDisabled("模式：");
        ImGui.SameLine();
        if (ImGui.RadioButton("跟随主色", edgeMode == 0))
            p.EdgeMode = 0;
        ImGui.SameLine();
        if (ImGui.RadioButton("固定颜色", edgeMode == 1))
            p.EdgeMode = 1;
        ImGui.SameLine();
        if (ImGui.RadioButton("独立炫彩", edgeMode == 2))
            p.EdgeMode = 2;

        edgeMode = EffectRenderer.NormalizeEdgeMode(p.EdgeMode);

        if (edgeMode == 0)
        {
            ImGui.TextDisabled("描边自动跟随字体主色，通过下方描边强度调节明暗对比。");
        }
        else if (edgeMode == 1)
        {
            var edgeHex = EffectRenderer.NormalizeHexOrDefault(p.EdgeColorHex, "#3A1C2E");
            var edgeCol = ColorHelper.HexToVector3(edgeHex);
            ImGui.SetNextItemWidth(MathF.Min(240f, MathF.Max(140f, ImGui.GetContentRegionAvail().X * 0.6f)));
            if (ImGui.ColorEdit3("描边颜色", ref edgeCol))
                p.EdgeColorHex = ColorHelper.Vector3ToHex(edgeCol);
        }
        else
        {
            int fillMode = EffectRenderer.NormalizeFillMode(p.FillMode);
            if (fillMode == 0)
            {
                ImGui.TextDisabled($"复用上方特效与配色预设（当前色带：{resolved.Name}），以独立相位流动。");
            }
            else
            {
                ImGui.TextDisabled("当前主色为固定颜色，可在此直接选择描边炫彩特效与配色：");
                DrawPaletteAndEffectControls(p, resolved);
            }
        }

        var edgeIntensity = EffectRenderer.NormalizeEdgeIntensity(p.EdgeIntensity);
        ImGui.SetNextItemWidth(MathF.Min(240f, MathF.Max(140f, ImGui.GetContentRegionAvail().X * 0.6f)));
        if (ImGui.SliderFloat("描边强度", ref edgeIntensity, 0.2f, 1.5f, "%.2fx"))
            p.EdgeIntensity = Math.Clamp(edgeIntensity, 0.2f, 1.5f);

        ImGui.EndDisabled();

        ImGui.Unindent(4f);
        ImGui.PopID();
    }

    // ---------------------------------------------------------------- 共用：特效卡片 + 速度 + 配色预设卡片 + 色盘

    private static void DrawPaletteAndEffectControls(NameplateProfile p, Palette resolved)
    {
        ImGui.TextUnformatted("炫彩样式");
        ImGui.SameLine();
        ImGui.TextDisabled($"（当前色带：{resolved.Name}）");

        DrawEffectCards(p);

        ImGui.Spacing();
        var speed = p.FlowSpeed;
        ImGui.SetNextItemWidth(MathF.Min(240f, MathF.Max(140f, ImGui.GetContentRegionAvail().X * 0.6f)));
        if (ImGui.SliderFloat("流动速度", ref speed, 0.2f, 3.0f, "%.1fx"))
            p.FlowSpeed = speed;

        ImGui.Spacing();
        ImGui.TextUnformatted("配色预设");
        if (!string.IsNullOrWhiteSpace(p.PaletteId))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("恢复两色"))
                ClearPreset(p);
        }

        DrawPresetCards(p);

        ImGui.Spacing();
        DrawColourStops(p);
    }

    // ---------------------------------------------------------------- 特效卡片网格（带 32 点实时动态色带）

    private static void DrawEffectCards(NameplateProfile p)
    {
        int currentEffect = (int)EffectRenderer.NormalizeEffect(p.EffectId);
        float availW = MathF.Max(200f, ImGui.GetContentRegionAvail().X);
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

            const float padX = 7f;
            const float padTop = 4f;
            uint textCol = selected ? 0xFFFFFFFFu : 0xDCE8ECF5u;
            string label = selected ? $"● {EffectNames[i]}" : EffectNames[i];
            dl.AddText(pos + new Vector2(padX, padTop), textCol, label);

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

        dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), 0x44FFFFFFu, 2f, 0, 1f);
    }

    // ---------------------------------------------------------------- 配色预设卡片网格

    private static void DrawPresetCards(NameplateProfile p)
    {
        var presets = PalettePresets.All;
        int totalCards = presets.Count + 1;

        float availW = MathF.Max(200f, ImGui.GetContentRegionAvail().X);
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
            uint textCol = selected ? 0xFFFFFFFFu : 0xDCE8ECF5u;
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

        dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), 0x44FFFFFFu, 2f, 0, 1f);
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

        dl.AddRect(new Vector2(x0, y0), new Vector2(x1, y1), 0x44FFFFFFu, 2f, 0, 1f);
    }

    // ---------------------------------------------------------------- 色节点

    private static void DrawColourStops(NameplateProfile p)
    {
        var stops = p.CustomPaletteHexes;

        if (stops == null || stops.Length == 0)
        {
            ImGui.TextUnformatted("自定义色盘");
            ImGui.SameLine();
            if (ImGui.SmallButton("开启多色节点"))
                EnableCustomPalette(p);

            ImGui.SameLine();
            ImGui.TextDisabled(string.IsNullOrWhiteSpace(p.PaletteId)
                ? "（当前两色生效）"
                : "（切回两色自选后生效）");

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
