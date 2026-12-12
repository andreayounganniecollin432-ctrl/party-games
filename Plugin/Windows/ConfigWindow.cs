using System;
using System.IO;
using System.Numerics;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Windows;

public class ConfigWindow : Window
{
    private readonly Plugin plugin;
    private readonly Configuration config;
    private readonly SyncClient syncClient;
    private readonly StickerManager stickerManager;
    private readonly IObjectTable objectTable;

    private string customPngPath = string.Empty;
    private string importMessage = string.Empty;

    // 改动自动同步：拖动滑块时不要每帧都发网络，节流到 0.8 秒
    private string lastFingerprint = string.Empty;
    private DateTime lastAutoSyncUtc = DateTime.MinValue;

    // 自定义铭牌仅本地保存，节流 0.5 秒写入磁盘
    private bool customPlateDirty;
    private DateTime lastCustomPlateSaveUtc = DateTime.MinValue;

    public ConfigWindow(
        Plugin plugin,
        Configuration config,
        SyncClient syncClient,
        StickerManager stickerManager,
        IObjectTable objectTable)
        : base("NameplateSync - 玩家 ID 个性化与贴纸同步###NameplateSyncConfig")
    {
        this.plugin = plugin;
        this.config = config;
        this.syncClient = syncClient;
        this.stickerManager = stickerManager;
        this.objectTable = objectTable;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(440, 520),
            MaximumSize = new Vector2(720, 900),
        };
    }

    public override void Draw()
    {
        var p = config.MyProfile;

        ImGui.TextColored(
            syncClient.IsConnected ? new Vector4(0.4f, 0.95f, 0.5f, 1f) : new Vector4(1f, 0.65f, 0.35f, 1f),
            $"同步状态: {syncClient.StatusText}");

        ImGui.Separator();

        // 1. 基础开关
        var enabled = p.Enabled;
        if (ImGui.Checkbox("启用我的 ID 个性化", ref enabled))
        {
            p.Enabled = enabled;
            SaveAndSync();
        }

        ImGui.SameLine();
        var showOthers = config.ShowOthers;
        if (ImGui.Checkbox("显示其他人的个性化 ID 与贴纸", ref showOthers))
        {
            config.ShowOthers = showOthers;
            plugin.SaveConfig();
        }

        var hideFc = config.HideFreeCompanyTag;
        if (ImGui.Checkbox("隐藏部队名称", ref hideFc))
        {
            config.HideFreeCompanyTag = hideFc;
            plugin.SaveConfig();
            plugin.RequestNamePlateRedraw();
        }

        // 2. 自定义显示名与颜色
        if (ImGui.CollapsingHeader("名称与颜色设置", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var customName = p.CustomName;
            if (ImGui.InputText("自定义显示名称 (留空用原ID)", ref customName, 48))
            {
                p.CustomName = customName;
            }

            EffectPanel.Draw(p);
        }

        // 3. 自定义铭牌（仅自己可见，不同步）
        if (ImGui.CollapsingHeader("自定义铭牌"))
        {
            DrawCustomPlateSection();
        }

        // 4. 贴纸元素设置（猫肉垫等）
        if (ImGui.CollapsingHeader("ID 旁贴纸元素（猫肉垫等）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var enableSticker = p.EnableSticker;
            if (ImGui.Checkbox("在 ID 旁显示贴纸", ref enableSticker))
            {
                p.EnableSticker = enableSticker;
            }

            if (p.EnableSticker)
            {
                // 选择内置贴纸
                int currentIdx = 0;
                var labels = new string[StickerManager.BuiltinStickers.Length];
                for (int i = 0; i < StickerManager.BuiltinStickers.Length; i++)
                {
                    labels[i] = StickerManager.BuiltinStickers[i].Label;
                    if (StickerManager.BuiltinStickers[i].Id == p.StickerId)
                        currentIdx = i;
                }

                if (ImGui.Combo("贴纸样式", ref currentIdx, labels, labels.Length))
                {
                    p.StickerId = StickerManager.BuiltinStickers[currentIdx].Id;
                }

                // 预览当前贴纸
                var tex = stickerManager.GetStickerTexture(p.StickerId, p.CustomStickerBase64);
                if (tex != null)
                {
                    ImGui.SameLine();
                    ImGui.Image(tex.Handle, new Vector2(28, 28));
                }

                // 自定义 PNG 导入
                if (p.StickerId == "custom")
                {
                    ImGui.InputText("本地 PNG 路径 (<=64KB)", ref customPngPath, 260);
                    ImGui.SameLine();
                    if (ImGui.Button("导入"))
                    {
                        TryImportCustomPng();
                    }
                    if (!string.IsNullOrEmpty(importMessage))
                    {
                        ImGui.TextWrapped(importMessage);
                    }
                }

                int posIdx = (int)p.StickerPos;
                string[] posLabels = ["ID 左侧", "ID 右侧", "左右两侧"];
                if (ImGui.Combo("贴纸位置", ref posIdx, posLabels, posLabels.Length))
                {
                    p.StickerPos = (StickerPosition)posIdx;
                }

                var size = p.StickerSize;
                if (ImGui.SliderFloat("贴纸大小 (px)", ref size, 14f, 48f, "%.0f"))
                    p.StickerSize = size;

                var ovX = p.OverlayOffsetX;
                if (ImGui.SliderFloat("整体左右移动 (px)", ref ovX, -150f, 150f, "%.0f"))
                    p.OverlayOffsetX = ovX;

                var ovW = p.OverlayHalfWidth;
                if (ImGui.SliderFloat("ID 适配宽度 (px)", ref ovW, 16f, 180f, "%.0f"))
                    p.OverlayHalfWidth = ovW;

                var offX = p.StickerOffsetX;
                if (ImGui.SliderFloat("贴纸额外间距 (px)", ref offX, -60f, 60f, "%.0f"))
                    p.StickerOffsetX = offX;

                var offY = p.StickerOffsetY;
                if (ImGui.SliderFloat("整体上下微调 (px)", ref offY, -120f, 120f, "%.0f"))
                    p.StickerOffsetY = offY;
            }
        }

        // 5. 同步服务器设置
        if (ImGui.CollapsingHeader("同步服务器设置"))
        {
            var enableSync = config.EnableSync;
            if (ImGui.Checkbox("开启云端同步", ref enableSync))
            {
                config.EnableSync = enableSync;
                plugin.SaveConfig();
                if (enableSync) syncClient.Start(); else syncClient.Stop();
            }

            var url = config.ServerUrl;
            if (ImGui.InputText("WebSocket 服务器地址", ref url, 200))
            {
                config.ServerUrl = url;
            }

            if (ImGui.Button("重新连接服务器"))
            {
                plugin.SaveConfig();
                syncClient.Start();
            }
        }

        ImGui.Spacing();
        if (ImGui.Button("保存并同步到云端", new Vector2(-1, 32)))
        {
            SaveAndSync();
        }

        // 任何一项改动（粒子开关、数量、颜色、贴纸…）都会在 0.8 秒内自动上云，
        // 不用再依赖玩家记得点上面那个按钮。
        AutoSyncIfChanged();
    }

    /// <summary>配置有变化就自动保存并同步，节流 0.8 秒；关闭窗口时强制同步一次。</summary>
    private void AutoSyncIfChanged(bool force = false)
    {
        var p = config.MyProfile;
        var fp = string.Join('|',
            p.Enabled, p.CustomName, p.UseGradient, p.FlowMode, p.FlowSpeed,
            p.EffectId, p.PaletteId ?? string.Empty,
            p.CustomPaletteHexes is { Length: > 0 } ? string.Join(',', p.CustomPaletteHexes) : string.Empty,
            p.FillMode, p.FillColorHex ?? string.Empty,
            p.EdgeMode, p.EdgeColorHex ?? string.Empty, p.EdgeIntensity,
            p.ParticleKindId,
            p.ParticleScale, p.ParticleFollowPalette, p.EdgeStrength,
            p.EnableFancyFx, p.SparkleCount,
            p.StartColorHex, p.EndColorHex, p.GlowColorHex,
            p.EnableSticker, p.StickerId, p.StickerPos, p.StickerSize,
            p.OverlayOffsetX, p.OverlayHalfWidth, p.StickerOffsetX, p.StickerOffsetY,
            p.CustomStickerBase64?.Length ?? 0);

        if (fp == lastFingerprint)
            return;

        var now = DateTime.UtcNow;
        // 节流期间不更新 fingerprint，下一帧会重试，保证最后一次改动一定会发出去
        if (!force && (now - lastAutoSyncUtc).TotalMilliseconds < 800)
            return;

        lastFingerprint = fp;
        lastAutoSyncUtc = now;

        try
        {
            SaveAndSync();
        }
        catch
        {
            // 网络暂时不可用时不要打断 UI，下次改动会再试
        }
    }

    public override void OnClose()
    {
        FlushCustomPlateSave(force: true);
        AutoSyncIfChanged(force: true);
        base.OnClose();
    }

    private void DrawCustomPlateSection()
    {
        ImGui.PushID("CustomPlate");
        ImGui.TextDisabled("只影响你自己，其他人看到的是原版名牌");

        var enablePlate = config.EnableCustomPlate;
        if (ImGui.Checkbox("启用自定义铭牌", ref enablePlate))
        {
            config.EnableCustomPlate = enablePlate;
            customPlateDirty = false;
            lastCustomPlateSaveUtc = DateTime.UtcNow;
            plugin.SaveConfig();
            plugin.RequestNameplateRedraw();
        }

        // 底板样式：贴图（固定配色）/ 程序化（可用起止色调色）
        int plateStyle = Math.Clamp(config.PlateStyle, 0, 1);
        string[] plateStyles = ["美术贴图（固定配色）", "程序化渐变（可调色）"];
        if (ImGui.Combo("底板样式", ref plateStyle, plateStyles, plateStyles.Length))
        {
            config.PlateStyle = plateStyle;
            customPlateDirty = true;
        }

        // 不透明度：铭牌画在游戏 UI 之上，实心会盖住血条 / 小队 / 目标框，
        // 调低可以让底下的游戏 UI 透出来
        var plateOpacity = config.PlateOpacity;
        if (ImGui.SliderFloat("底板不透明度", ref plateOpacity, 0.2f, 1.0f, "%.2f"))
        {
            config.PlateOpacity = plateOpacity;
            customPlateDirty = true;
        }
        if (config.PlateOpacity < 0.95f)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(降低可透出血条/小队)");
        }

        if (config.PlateStyle == 1)
        {
            var startCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(config.PlateStartHex) ? "#D63BFF" : config.PlateStartHex);
            if (ImGui.ColorEdit3("起点色", ref startCol))
            {
                config.PlateStartHex = ColorHelper.Vector3ToHex(startCol);
                customPlateDirty = true;
            }

            var endCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(config.PlateEndHex) ? "#7B2CBF" : config.PlateEndHex);
            if (ImGui.ColorEdit3("终点色", ref endCol))
            {
                config.PlateEndHex = ColorHelper.Vector3ToHex(endCol);
                customPlateDirty = true;
            }
        }
        else
        {
            ImGui.TextDisabled("贴图模式配色固定；切到「程序化渐变」才能调起止色。");
        }

        var glowCol = ColorHelper.HexToVector3(
            string.IsNullOrWhiteSpace(config.PlateGlowHex) ? "#FF6AF0" : config.PlateGlowHex);
        if (ImGui.ColorEdit3("发光色", ref glowCol))
        {
            config.PlateGlowHex = ColorHelper.Vector3ToHex(glowCol);
            customPlateDirty = true;
        }

        var plateScale = config.PlateScale;
        if (ImGui.SliderFloat("铭牌缩放", ref plateScale, 0.6f, 1.6f, "%.2fx"))
        {
            config.PlateScale = plateScale;
            customPlateDirty = true;
        }

        var offsetX = config.PlateOffsetX;
        if (ImGui.SliderFloat("X 偏移 (px)", ref offsetX, -200f, 200f, "%.0f"))
        {
            config.PlateOffsetX = offsetX;
            customPlateDirty = true;
        }

        var offsetY = config.PlateOffsetY;
        if (ImGui.SliderFloat("Y 偏移 (px)", ref offsetY, -200f, 200f, "%.0f"))
        {
            config.PlateOffsetY = offsetY;
            customPlateDirty = true;
        }

        FlushCustomPlateSave(force: false);
        ImGui.PopID();
    }

    private void FlushCustomPlateSave(bool force)
    {
        if (!customPlateDirty)
            return;

        var now = DateTime.UtcNow;
        if (!force && (now - lastCustomPlateSaveUtc).TotalMilliseconds < 500)
            return;

        customPlateDirty = false;
        lastCustomPlateSaveUtc = now;
        plugin.SaveConfig();
    }

    private void TryImportCustomPng()
    {
        try
        {
            if (!File.Exists(customPngPath))
            {
                importMessage = "文件不存在，请检查路径。";
                return;
            }
            var bytes = File.ReadAllBytes(customPngPath);
            if (bytes.Length > 65536)
            {
                importMessage = $"文件过大 ({bytes.Length / 1024}KB)，请压缩至 64KB 以内（建议 64x64 PNG）。";
                return;
            }
            config.MyProfile.CustomStickerBase64 = Convert.ToBase64String(bytes);
            importMessage = $"导入成功 ({bytes.Length / 1024}KB)！点击下方保存并同步即可生效。";
        }
        catch (Exception ex)
        {
            importMessage = $"导入失败: {ex.Message}";
        }
    }

    private void SaveAndSync()
    {
        if (objectTable.LocalPlayer != null)
        {
            config.MyProfile.PlayerKey = NameplateService.GetPlayerKey(objectTable.LocalPlayer);
        }
        plugin.SaveConfig();
        plugin.RequestNameplateRedraw();
        _ = syncClient.PublishProfileAsync(config.MyProfile);
    }
}
