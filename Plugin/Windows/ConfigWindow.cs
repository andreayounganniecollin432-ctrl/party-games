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

        // 2. 自定义显示名与颜色
        if (ImGui.CollapsingHeader("名称与颜色设置", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var customName = p.CustomName;
            if (ImGui.InputText("自定义显示名称 (留空用原ID)", ref customName, 48))
            {
                p.CustomName = customName;
            }

            var useGrad = p.UseGradient;
            if (ImGui.Checkbox("启用渐变色", ref useGrad))
            {
                p.UseGradient = useGrad;
                p.SyncFromLegacy();
            }

            int flowMode = p.FlowMode;
            string[] flowLabels = ["静态（无流光）", "双色往返流光", "炫彩彩虹流光"];
            if (ImGui.Combo("流光特效", ref flowMode, flowLabels, flowLabels.Length))
            {
                p.FlowMode = flowMode;
                p.SyncFromLegacy();
            }

            if (p.FlowMode > 0)
            {
                var speed = p.FlowSpeed;
                if (ImGui.SliderFloat("流光速度", ref speed, 0.2f, 3.0f, "%.1fx"))
                    p.FlowSpeed = speed;
            }

            // 粒子独立于流光模式：选了「静态」配色也能有星光粒子
            var fancyFx = p.EnableFancyFx;
            if (ImGui.Checkbox("开启星光粒子特效", ref fancyFx))
            {
                p.EnableFancyFx = fancyFx;
                p.SyncFromLegacy();
            }

            if (p.EnableFancyFx)
            {
                var cnt = p.SparkleCount;
                if (ImGui.SliderInt("星光粒子数量", ref cnt, 4, 24))
                    p.SparkleCount = cnt;
            }

            ImGui.TextUnformatted("一键配色预设:");
            if (ImGui.Button("炫彩彩虹"))
            {
                p.UseGradient = true; p.FlowMode = 2; p.FlowSpeed = 1.2f;
                p.StartColorHex = "#FF6B9D"; p.EndColorHex = "#6BCBFF"; p.GlowColorHex = "#2A1538";
                p.SyncFromLegacy();
            }
            ImGui.SameLine();
            if (ImGui.Button("樱花粉蓝"))
            {
                p.UseGradient = true; p.FlowMode = 1; p.FlowSpeed = 1.0f;
                p.StartColorHex = "#FF9EBB"; p.EndColorHex = "#9ED8FF"; p.GlowColorHex = "#3A1C2E";
                p.SyncFromLegacy();
            }
            ImGui.SameLine();
            if (ImGui.Button("鎏金星光"))
            {
                p.UseGradient = true; p.FlowMode = 1; p.FlowSpeed = 1.1f;
                p.StartColorHex = "#FFF1A8"; p.EndColorHex = "#FF9D3B"; p.GlowColorHex = "#4A2600";
                p.SyncFromLegacy();
            }

            if (ImGui.Button("幻紫极光"))
            {
                p.UseGradient = true; p.FlowMode = 1; p.FlowSpeed = 1.0f;
                p.StartColorHex = "#D48CFF"; p.EndColorHex = "#5CE1E6"; p.GlowColorHex = "#231242";
                p.SyncFromLegacy();
            }
            ImGui.SameLine();
            if (ImGui.Button("冰晶薄荷"))
            {
                p.UseGradient = true; p.FlowMode = 1; p.FlowSpeed = 0.9f;
                p.StartColorHex = "#A8F9FF"; p.EndColorHex = "#7BFFB2"; p.GlowColorHex = "#0D3B3E";
                p.SyncFromLegacy();
            }
            ImGui.SameLine();
            if (ImGui.Button("炽焰绯红"))
            {
                p.UseGradient = true; p.FlowMode = 1; p.FlowSpeed = 1.3f;
                p.StartColorHex = "#FF4D6D"; p.EndColorHex = "#FFB703"; p.GlowColorHex = "#4A0A14";
                p.SyncFromLegacy();
            }

            var startCol = ColorHelper.HexToVector3(p.StartColorHex);
            if (ImGui.ColorEdit3(p.UseGradient ? "渐变起始色" : "名字颜色", ref startCol))
            {
                p.StartColorHex = ColorHelper.Vector3ToHex(startCol);
            }

            if (p.UseGradient)
            {
                var endCol = ColorHelper.HexToVector3(p.EndColorHex);
                if (ImGui.ColorEdit3("渐变结束色", ref endCol))
                {
                    p.EndColorHex = ColorHelper.Vector3ToHex(endCol);
                }
            }

            var glowCol = ColorHelper.HexToVector3(p.GlowColorHex);
            if (ImGui.ColorEdit3("描边/发光颜色", ref glowCol))
            {
                p.GlowColorHex = ColorHelper.Vector3ToHex(glowCol);
            }
        }

        // 3. 贴纸元素设置（猫肉垫等）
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

        // 4. 同步服务器设置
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
            p.EffectId, p.PaletteId ?? string.Empty, p.ParticleKindId,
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
        AutoSyncIfChanged(force: true);
        base.OnClose();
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
        _ = syncClient.PublishProfileAsync(config.MyProfile);
    }
}
