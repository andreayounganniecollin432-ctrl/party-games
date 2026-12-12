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
/// 「名称与颜色」里的特效面板：实时预览 + 10 种特效 + 色带/色盘 + 粒子选择。
/// 预览走的就是名牌用的同一个 EffectRenderer，所以所见即所得。
/// </summary>
public static class EffectPanel
{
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

    private static readonly string[] PresetLabels = BuildPresetLabels();

    private static string[] BuildPresetLabels()
    {
        var variants = PalettePresets.AllVariants;
        var labels = new string[variants.Count + 1];
        labels[0] = "无预设（双色渐变）";
        for (int i = 0; i < variants.Count; i++)
            labels[i + 1] = variants[i].DisplayName;
        return labels;
    }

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
    /// 应用「配色预设」下拉框选择；索引 0 为关闭预设，索引 > 0 写入预设与默认特效并清除自定义色盘。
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
        p.CustomPaletteHexes = null;   // 用预设就清掉自定义
    }

    /// <summary>
    /// 关闭预设与自定义色盘，回落到双色渐变（保留当前字体特效）。
    /// </summary>
    public static void ClearPreset(NameplateProfile p)
    {
        p.PaletteId = null;
        p.CustomPaletteHexes = null;   // 彻底回到两色，保留当前 p.EffectId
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

        DrawPreview(p, palette);

        ImGui.Spacing();

        // ---------------------------------------------------------- 字体特效
        int effect = (int)EffectRenderer.NormalizeEffect(p.EffectId);
        if (ImGui.Combo("字体特效", ref effect, EffectNames, EffectNames.Length))
            p.EffectId = effect;

        var speed = p.FlowSpeed;
        if (ImGui.SliderFloat("速度", ref speed, 0.2f, 3.0f, "%.1fx"))
            p.FlowSpeed = speed;

        DrawFillAndEdgeControls(p);

        // ---------------------------------------------------------- 预设
        if (PalettePresets.AllVariants.Count > 0)
        {
            int current = GetPresetComboIndex(p);
            if (ImGui.Combo("配色预设", ref current, PresetLabels, PresetLabels.Length))
                ApplyPresetSelection(p, current);

            if (!string.IsNullOrWhiteSpace(p.PaletteId))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("清除预设"))
                    ClearPreset(p);
            }
        }

        var resolved = PalettePresets.Resolve(p);
        ImGui.TextDisabled($"当前色带：{resolved.Name}");

        // ---------------------------------------------------------- 色盘 / 色节点
        ImGui.Separator();
        DrawColourStops(p);

        // ---------------------------------------------------------- 粒子
        ImGui.Separator();
        ImGui.TextUnformatted("粒子特效");

        int kind = Math.Clamp(p.ParticleKindId, 0, ParticleNames.Length - 1);
        if (ImGui.Combo("样式", ref kind, ParticleNames, ParticleNames.Length))
            p.ParticleKindId = kind;

        if (p.ParticleKindId > 0)
        {
            var count = p.SparkleCount;
            if (ImGui.SliderInt("数量", ref count, 4, 24))
                p.SparkleCount = count;

            var scale = p.ParticleScale;
            if (ImGui.SliderFloat("大小", ref scale, 0.5f, 2.0f, "%.1fx"))
                p.ParticleScale = scale;

            var follow = p.ParticleFollowPalette;
            if (ImGui.Checkbox("颜色跟随色带", ref follow))
                p.ParticleFollowPalette = follow;
        }
    }

    // ---------------------------------------------------------------- 预览

    private static void DrawPreview(NameplateProfile p, Palette palette)
    {
        var text = string.IsNullOrWhiteSpace(p.CustomName) ? "珊瑚珊瑚珊瑚" : p.CustomName;
        var se = EffectRenderer.Build(text, p, palette);

        var start = ImGui.GetCursorScreenPos();
        var width = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        var height = ImGui.GetTextLineHeight() * 2.4f;

        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(start, start + new Vector2(width, height), 0x33000000, 6f);
        dl.AddRect(start, start + new Vector2(width, height), 0x33FFFFFF, 6f, 0, 1f);

        ImGui.SetCursorScreenPos(start + new Vector2(10f, height * 0.18f));
        var style = new SeStringDrawParams
        {
            Color = 0xFFFFFFFF,
            Font = UiBuilder.DefaultFont,
            FontSize = UiBuilder.DefaultFontSizePx * 1.35f,
            WrapWidth = float.MaxValue,
            EdgeStrength = p.EdgeStrength,
            Edge = true,
        };
        ImGuiHelpers.SeStringWrapped(se.Encode(), style);

        ImGui.SetCursorScreenPos(start + new Vector2(0f, height + 6f));
        ImGui.TextDisabled("↑ 预览（和游戏内名牌同一套渲染）");
    }

    // ---------------------------------------------------------------- 色节点

    private static void DrawColourStops(NameplateProfile p)
    {
        var stops = p.CustomPaletteHexes;

        if (stops == null || stops.Length == 0)
        {
            ImGui.TextUnformatted("颜色");
            ImGui.SameLine();
            if (ImGui.Button("自定义色盘"))
                EnableCustomPalette(p);

            ImGui.SameLine();
            ImGui.TextDisabled(string.IsNullOrWhiteSpace(p.PaletteId)
                ? "（当前用两色渐变）"
                : "（当前用预设，清除预设后以下两色生效）");

            // 没开自定义时，仍然给两个颜色选择器，直接改两色
            var startCol = ColorHelper.HexToVector3(p.StartColorHex);
            if (ImGui.ColorEdit3("起始色", ref startCol))
                p.StartColorHex = ColorHelper.Vector3ToHex(startCol);

            var endCol = ColorHelper.HexToVector3(p.EndColorHex);
            if (ImGui.ColorEdit3("结束色", ref endCol))
                p.EndColorHex = ColorHelper.Vector3ToHex(endCol);

            return;
        }

        ImGui.TextUnformatted($"色节点（{stops.Length}/8）");
        ImGui.SameLine();
        if (ImGui.Button("改用两色模式"))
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

        if (list.Count < 8 && ImGui.Button("+ 添加色节点"))
        {
            // 插在中间，位置取中点
            list.Add($"#FFFFFF@{MathF.Round(50f):0}");
        }

        ImGui.SameLine();
        if (ImGui.Button("彩虹色盘"))
        {
            p.PaletteId = null;
            list.Clear();
            for (int i = 0; i < 7; i++)
            {
                var rgb = PaletteUtil.HsvToRgb(i / 7f, 0.72f, 1f);
                list.Add($"{ColorHelper.Vector3ToHex(rgb)}@{MathF.Round(i / 6f * 100f):0}");
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("保存为预设配色"))
        {
            p.PaletteId = null;
            // 存进自定义字段即可，同步会自动带上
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

    // ---------------------------------------------------------------- 主色与描边模式

    private static void DrawFillAndEdgeControls(NameplateProfile p)
    {
        int fillMode = EffectRenderer.NormalizeFillMode(p.FillMode);
        if (ImGui.Combo("主色", ref fillMode, FillModeNames, FillModeNames.Length))
            p.FillMode = fillMode;

        if (fillMode == 1)
        {
            var fillHex = EffectRenderer.NormalizeHexOrDefault(p.FillColorHex, "#FFFFFF");
            var fillCol = ColorHelper.HexToVector3(fillHex);
            if (ImGui.ColorEdit3("固定主色", ref fillCol))
                p.FillColorHex = ColorHelper.Vector3ToHex(fillCol);
        }

        int edgeMode = EffectRenderer.NormalizeEdgeMode(p.EdgeMode);
        if (ImGui.Combo("描边", ref edgeMode, EdgeModeNames, EdgeModeNames.Length))
            p.EdgeMode = edgeMode;

        if (edgeMode == 1)
        {
            var edgeHex = EffectRenderer.NormalizeHexOrDefault(p.EdgeColorHex, "#3A1C2E");
            var edgeCol = ColorHelper.HexToVector3(edgeHex);
            if (ImGui.ColorEdit3("固定描边色", ref edgeCol))
                p.EdgeColorHex = ColorHelper.Vector3ToHex(edgeCol);
        }

        if (edgeMode != 2)
        {
            var edgeIntensity = EffectRenderer.NormalizeEdgeIntensity(p.EdgeIntensity);
            if (ImGui.SliderFloat("描边强度", ref edgeIntensity, 0.2f, 1.5f, "%.2fx"))
                p.EdgeIntensity = Math.Clamp(edgeIntensity, 0.2f, 1.5f);
        }
    }
}
