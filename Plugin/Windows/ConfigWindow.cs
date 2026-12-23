using System;
using System.IO;
using System.Numerics;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using NameplateSync.Effects;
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
    private readonly PlateFontManager plateFontManager;
    private readonly Func<string?> getCurrentLocalPlayerKey;

    private string customPngPath = string.Empty;
    private string importMessage = string.Empty;
    private string identityNotice = string.Empty;

    private string deleteTargetKey = string.Empty;
    private string? pendingDeleteKey;
    private bool deleteInProgress;
    private string deleteFeedback = string.Empty;
    private bool deleteFeedbackIsError;

    private bool pendingMigrateConfirm;
    private string migrateFeedback = string.Empty;
    private bool migrateFeedbackIsError;

    // 改动自动同步：拖动滑块时不要每帧都发网络，节流到 0.8 秒
    private string lastFingerprint = string.Empty;
    private DateTime lastAutoSyncUtc = DateTime.MinValue;

    public ConfigWindow(
        Plugin plugin,
        Configuration config,
        SyncClient syncClient,
        StickerManager stickerManager,
        IObjectTable objectTable,
        PlateFontManager plateFontManager,
        Func<string?> getCurrentLocalPlayerKey)
        : base("NameplateSync - 玩家 ID 个性化与贴纸同步###NameplateSyncConfig")
    {
        this.plugin = plugin;
        this.config = config;
        this.syncClient = syncClient;
        this.stickerManager = stickerManager;
        this.objectTable = objectTable;
        this.plateFontManager = plateFontManager;
        this.getCurrentLocalPlayerKey = getCurrentLocalPlayerKey;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(440, 520),
            MaximumSize = new Vector2(720, 900),
        };
    }

    public override void Draw()
    {
        var p = config.MyProfile;

        string onlinePart;
        if (syncClient.IsConnected)
        {
            string onlineStr = syncClient.OnlineCount > 0 ? syncClient.OnlineCount.ToString() : "--";
            string profileStr = syncClient.ProfileCount > 0 ? syncClient.ProfileCount.ToString() : "--";
            onlinePart = $"在线 {onlineStr} 人 · 已收录 {profileStr} 份配置";
        }
        else
        {
            onlinePart = "离线";
        }

        ImGui.TextColored(
            syncClient.IsConnected ? new Vector4(0.4f, 0.95f, 0.5f, 1f) : new Vector4(1f, 0.65f, 0.35f, 1f),
            $"同步状态: {syncClient.StatusText}  |  {onlinePart}");

        string? currentKey = getCurrentLocalPlayerKey();
        bool hasBoundOwner = !string.IsNullOrWhiteSpace(p.PlayerKey);
        bool isProfileOwner = currentKey != null && NameplateService.IsProfileOwner(p, currentKey);
        bool isOtherAccount = hasBoundOwner && currentKey != null && !isProfileOwner;

        if (isOtherAccount)
        {
            ImGui.TextColored(
                new Vector4(1f, 0.72f, 0.30f, 1f),
                $"⚠ 当前角色 ({currentKey}) 不是配置所属角色 ({p.PlayerKey})：本页配置不会应用到当前角色，也不会上传到云端。");

            // 仅对尚未记录 ContentId 的旧版本配置提供手动改名/转服迁移入口；
            // 已记录 ContentId 却不匹配时，说明确认为另一个不同角色，不提供迁移。
            if (config.OwnerContentId == 0)
            {
                if (ImGui.SmallButton("这是我改名/转服前的旧角色，迁移配置到当前角色##MigrateOldOwner"))
                {
                    pendingMigrateConfirm = true;
                    migrateFeedback = string.Empty;
                }

                if (pendingMigrateConfirm)
                {
                    ImGui.TextColored(
                        new Vector4(1f, 0.72f, 0.30f, 1f),
                        $"确认把配置从「{p.PlayerKey}」迁移到「{currentKey}」？旧名字的云端记录不会自动删除。");
                    if (ImGui.SmallButton("确认迁移##ConfirmMigrateOwner"))
                    {
                        pendingMigrateConfirm = false;
                        if (plugin.MigrateOwnerToCurrentCharacter())
                        {
                            lastFingerprint = BuildProfileFingerprint(config.MyProfile);
                            lastAutoSyncUtc = DateTime.UtcNow;
                            migrateFeedback = $"已将配置迁移至「{currentKey}」并同步上传。旧名字的云端记录仍保留，如需清理可在下方「同步服务器设置 → 清理云端记录」中删除。";
                            migrateFeedbackIsError = false;
                        }
                        else
                        {
                            migrateFeedback = "迁移失败：当前角色信息尚未加载完成，请稍后重试。";
                            migrateFeedbackIsError = true;
                        }
                    }
                    ImGui.SameLine();
                    if (ImGui.SmallButton("取消##CancelMigrateOwner"))
                    {
                        pendingMigrateConfirm = false;
                    }
                }
            }

            if (ImGui.SmallButton($"删除当前角色 ({currentKey}) 的云端脏记录"))
            {
                pendingDeleteKey = currentKey;
                deleteFeedback = string.Empty;
            }
            DrawPendingDeleteConfirmBar("top");
            if (!string.IsNullOrEmpty(deleteFeedback))
            {
                ImGui.TextColored(
                    deleteFeedbackIsError ? new Vector4(1f, 0.50f, 0.45f, 1f) : new Vector4(0.4f, 0.95f, 0.5f, 1f),
                    deleteFeedback);
            }
        }
        else if (hasBoundOwner)
        {
            pendingMigrateConfirm = false;
            ImGui.TextDisabled($"配置所属角色: {p.PlayerKey}");
            if (currentKey == null && plugin.IsLoggedIn)
            {
                ImGui.TextDisabled("正在读取当前角色信息…");
            }
        }
        else if (currentKey != null)
        {
            pendingMigrateConfirm = false;
            ImGui.TextDisabled($"配置尚未绑定角色（保存时将绑定到当前角色 {currentKey}）");
        }

        if (!string.IsNullOrEmpty(migrateFeedback))
        {
            ImGui.TextColored(
                migrateFeedbackIsError ? new Vector4(1f, 0.50f, 0.45f, 1f) : new Vector4(0.4f, 0.95f, 0.5f, 1f),
                migrateFeedback);
        }

        if (!string.IsNullOrEmpty(identityNotice))
        {
            ImGui.TextWrapped(identityNotice);
        }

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

        var d3d = config.EnableD3DLayer;
        if (ImGui.Checkbox("启用 D3D11 渲染层（实验性）", ref d3d))
        {
            config.EnableD3DLayer = d3d;
            plugin.SaveConfig();
        }
        if (config.EnableD3DLayer)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), "⚗ 实验性：如画面异常请关掉");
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

        // 3. 自定义铭牌（随 Profile 同步）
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

            ImGui.SameLine();
            if (ImGui.Button("重置身份绑定并清空本地配置"))
            {
                ResetIdentityAndLocalProfile();
            }
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("清空当前本地 MyProfile 与角色绑定，方便重新设置（不会删除服务器记录）。");
            }

            if (ImGui.TreeNode("清理云端记录"))
            {
                DrawCloudDeleteControls(p);
                ImGui.TreePop();
            }
        }

        ImGui.Spacing();
        ImGui.BeginDisabled(isOtherAccount);
        if (ImGui.Button("保存并同步到云端", new Vector2(-1, 32)))
        {
            SaveAndSync();
        }
        ImGui.EndDisabled();

        // 任何一项改动（粒子开关、数量、颜色、贴纸…）都会在 0.8 秒内自动上云，
        // 不用再依赖玩家记得点上面那个按钮。非配置所属角色登录时不触发自动同步。
        if (!isOtherAccount)
        {
            AutoSyncIfChanged();
        }
    }

    private static string BuildProfileFingerprint(NameplateProfile p)
    {
        return string.Join('|',
            p.Enabled, p.CustomName, p.UseGradient, p.FlowMode, p.FlowSpeed,
            p.EffectId, p.PaletteId ?? string.Empty,
            p.CustomPaletteHexes is { Length: > 0 } ? string.Join(',', p.CustomPaletteHexes) : string.Empty,
            p.FillMode, p.FillColorHex ?? string.Empty,
            p.EdgeEnabled, p.EdgeMode, p.EdgeColorHex ?? string.Empty, p.EdgeIntensity,
            p.ParticleKindId,
            p.ParticleScale, p.ParticleFollowPalette, p.EdgeStrength,
            p.EnableFancyFx, p.SparkleCount,
            p.StartColorHex, p.EndColorHex, p.GlowColorHex,
            p.EnableSticker, p.StickerId, p.StickerPos, p.StickerSize,
            p.OverlayOffsetX, p.OverlayHalfWidth, p.StickerOffsetX, p.StickerOffsetY,
            p.CustomStickerBase64?.Length ?? 0,
            p.PlateEnabled, p.PlateThemeId ?? string.Empty, p.PlateStyle,
            p.PlateVectorStyleId ?? string.Empty,
            p.PlateOpacity, p.PlateScale, p.PlateOffsetX, p.PlateOffsetY,
            p.PlateGlowHex ?? string.Empty, p.PlateStartHex ?? string.Empty, p.PlateEndHex ?? string.Empty,
            p.PlateCornerRadius, p.PlateOutlineWidth, p.PlateOutlineGap, p.PlateInnerOutlineWidth,
            p.PlateFillHex ?? string.Empty, p.PlateOutlineHex ?? string.Empty, p.PlateInnerOutlineHex ?? string.Empty,
            p.PlateShowPaws, p.PlatePawScale, p.PlatePawHex ?? string.Empty);
    }

    /// <summary>配置有变化就自动保存并同步，节流 0.8 秒；关闭窗口时强制同步一次。</summary>
    private void AutoSyncIfChanged(bool force = false)
    {
        var fp = BuildProfileFingerprint(config.MyProfile);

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

    public override void OnOpen()
    {
        plateFontManager.RefreshUserFonts();
        base.OnOpen();
    }

    public override void OnClose()
    {
        AutoSyncIfChanged(force: true);
        base.OnClose();
    }

    private void DrawCustomPlateSection()
    {
        var p = config.MyProfile;
        ImGui.PushID("CustomPlate");
        ImGui.TextDisabled("开启后可同步给其他装有插件的玩家；底板会覆盖游戏原字。");

        var enablePlate = p.PlateEnabled;
        if (ImGui.Checkbox("启用自定义铭牌", ref enablePlate))
        {
            p.PlateEnabled = enablePlate;
            SaveAndSync();
        }

        // 底板样式：贴图（固定配色）/ 程序化（可用起止色调色）/ 矢量绘制（任意缩放清晰、参数可调）
        int plateStyle = Math.Clamp(p.PlateStyle, 0, 2);
        string[] plateStyles = ["美术贴图（固定配色）", "程序化渐变（可调色）", "矢量绘制（清晰、可调）"];
        if (ImGui.Combo("底板样式", ref plateStyle, plateStyles, plateStyles.Length))
        {
            p.PlateStyle = plateStyle;
        }

        // 不透明度：铭牌画在游戏 UI 之上，实心会盖住血条 / 小队 / 目标框，
        // 调低可以让底下的游戏 UI 透出来
        var plateOpacity = p.PlateOpacity;
        if (ImGui.SliderFloat("底板不透明度", ref plateOpacity, 0.2f, 1.0f, "%.2f"))
        {
            p.PlateOpacity = plateOpacity;
        }
        if (p.PlateOpacity < 0.95f)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(降低可透出血条/小队)");
        }

        if (plateStyle == 2)
        {
            ImGui.TextDisabled("矢量模式全程由几何图元实时绘制，任意缩放不模糊、无位图锯齿。");
            DrawVectorStyleGrid(p);
            ImGui.Spacing();

            var cornerRadius = p.PlateCornerRadius;
            if (ImGui.SliderFloat("圆角半径", ref cornerRadius, 0f, 1f, "%.2f"))
                p.PlateCornerRadius = cornerRadius;

            var outerWidth = p.PlateOutlineWidth;
            if (ImGui.SliderFloat("外描边粗细", ref outerWidth, 1f, 6f, "%.1f px"))
                p.PlateOutlineWidth = outerWidth;

            var innerWidth = p.PlateInnerOutlineWidth;
            if (ImGui.SliderFloat("内描边粗细", ref innerWidth, 0f, 4f, "%.1f px"))
                p.PlateInnerOutlineWidth = innerWidth;

            var outlineGap = p.PlateOutlineGap;
            if (ImGui.SliderFloat("内外描边间距", ref outlineGap, 0f, 6f, "%.1f px"))
                p.PlateOutlineGap = outlineGap;

            var fillCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(p.PlateFillHex) ? "#FFFFFF" : p.PlateFillHex);
            if (ImGui.ColorEdit3("主体填充色", ref fillCol))
                p.PlateFillHex = ColorHelper.Vector3ToHex(fillCol);

            var outerCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(p.PlateOutlineHex) ? "#FFB6D5" : p.PlateOutlineHex);
            if (ImGui.ColorEdit3("外描边色", ref outerCol))
                p.PlateOutlineHex = ColorHelper.Vector3ToHex(outerCol);

            var innerCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(p.PlateInnerOutlineHex) ? "#FF7FA8" : p.PlateInnerOutlineHex);
            if (ImGui.ColorEdit3("内描边色", ref innerCol))
                p.PlateInnerOutlineHex = ColorHelper.Vector3ToHex(innerCol);

            string currentVecStyle = CustomPlateRenderer.NormalizeVectorStyleId(p.PlateVectorStyleId);
            if (currentVecStyle == "capsule")
            {
                var showPaws = p.PlateShowPaws;
                if (ImGui.Checkbox("附加猫爪装饰", ref showPaws))
                    p.PlateShowPaws = showPaws;
            }

            bool hasDecorControls = currentVecStyle is not ("cloud" or "petal")
                && (currentVecStyle != "capsule" || p.PlateShowPaws);
            if (hasDecorControls)
            {
                var pawScale = p.PlatePawScale;
                if (ImGui.SliderFloat("装饰大小", ref pawScale, 0.5f, 2.0f, "%.2fx"))
                    p.PlatePawScale = pawScale;

                var pawCol = ColorHelper.HexToVector3(
                    string.IsNullOrWhiteSpace(p.PlatePawHex) ? "#FF8FB8" : p.PlatePawHex);
                if (ImGui.ColorEdit3("装饰颜色", ref pawCol))
                    p.PlatePawHex = ColorHelper.Vector3ToHex(pawCol);
            }
        }
        else if (plateStyle == 1)
        {
            var startCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(p.PlateStartHex) ? "#D63BFF" : p.PlateStartHex);
            if (ImGui.ColorEdit3("起点色", ref startCol))
            {
                p.PlateStartHex = ColorHelper.Vector3ToHex(startCol);
            }

            var endCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(p.PlateEndHex) ? "#7B2CBF" : p.PlateEndHex);
            if (ImGui.ColorEdit3("终点色", ref endCol))
            {
                p.PlateEndHex = ColorHelper.Vector3ToHex(endCol);
            }
        }
        else
        {
            var themes = CustomPlateRenderer.PlateThemes;
            int themeIdx = 0;
            var themeLabels = new string[themes.Length];
            for (int i = 0; i < themes.Length; i++)
            {
                themeLabels[i] = themes[i].Label;
                if (string.Equals(themes[i].Id, p.PlateThemeId, StringComparison.OrdinalIgnoreCase))
                    themeIdx = i;
            }
            if (ImGui.Combo("铭牌主题", ref themeIdx, themeLabels, themeLabels.Length))
            {
                p.PlateThemeId = themes[themeIdx].Id;
            }

            ImGui.TextDisabled("贴图模式配色固定；切到「程序化渐变」或「矢量绘制」可自定义配色。");
        }

        if (plateStyle != 2)
        {
            var glowCol = ColorHelper.HexToVector3(
                string.IsNullOrWhiteSpace(p.PlateGlowHex) ? "#FF6AF0" : p.PlateGlowHex);
            if (ImGui.ColorEdit3("发光色", ref glowCol))
            {
                p.PlateGlowHex = ColorHelper.Vector3ToHex(glowCol);
            }
        }

        var plateScale = p.PlateScale;
        if (ImGui.SliderFloat("铭牌缩放", ref plateScale, 0.6f, 1.6f, "%.2fx"))
        {
            p.PlateScale = plateScale;
        }

        var offsetX = p.PlateOffsetX;
        if (ImGui.SliderFloat("X 偏移 (px)", ref offsetX, -200f, 200f, "%.0f"))
        {
            p.PlateOffsetX = offsetX;
        }

        var offsetY = p.PlateOffsetY;
        if (ImGui.SliderFloat("Y 偏移 (px)", ref offsetY, -200f, 200f, "%.0f"))
        {
            p.PlateOffsetY = offsetY;
        }

        ImGui.Separator();
        ImGui.TextUnformatted("铭牌文字与字体");
        ImGui.TextDisabled("文字炫彩与描边复用上方「名称与颜色」设置；内嵌字体仅含拉丁字形，中文自动回退系统字体。");

        var fontOptions = plateFontManager.Options;
        if (fontOptions.Count > 0)
        {
            int fontIdx = 0;
            var fontLabels = new string[fontOptions.Count];
            for (int i = 0; i < fontOptions.Count; i++)
            {
                fontLabels[i] = fontOptions[i].Label + plateFontManager.GetOptionStatusTag(fontOptions[i].Id);
                if (string.Equals(fontOptions[i].Id, p.PlateFontId, StringComparison.OrdinalIgnoreCase))
                    fontIdx = i;
            }

            ImGui.SetNextItemWidth(MathF.Max(140f, ImGui.GetContentRegionAvail().X - 140f));
            if (ImGui.Combo("字体", ref fontIdx, fontLabels, fontLabels.Length))
            {
                p.PlateFontId = fontOptions[fontIdx].Id;
                plugin.RequestNameplateRedraw();
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("刷新字体"))
            {
                plateFontManager.RefreshUserFonts();
            }
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip($"重新扫描自定义字体目录：\n{plateFontManager.UserFontsDirectory}\\*.ttf");
            }
        }

        var fontScale = p.PlateFontScale;
        if (ImGui.SliderFloat("字号倍率", ref fontScale, 0.7f, 1.6f, "%.2fx"))
        {
            p.PlateFontScale = fontScale;
            plugin.RequestNameplateRedraw();
        }

        var letterSpacing = p.PlateLetterSpacing;
        if (ImGui.SliderFloat("字间距 (px)", ref letterSpacing, -2f, 8f, "%.1f"))
        {
            p.PlateLetterSpacing = letterSpacing;
            plugin.RequestNameplateRedraw();
        }

        var outlineWidth = Math.Clamp(p.PlateTextOutlineWidth, 1, 3);
        if (ImGui.SliderInt("描边宽度 (px)", ref outlineWidth, 1, 3))
        {
            p.PlateTextOutlineWidth = outlineWidth;
            plugin.RequestNameplateRedraw();
        }

        var fontItalic = p.PlateFontItalic;
        if (ImGui.Checkbox("斜体", ref fontItalic))
        {
            p.PlateFontItalic = fontItalic;
            plugin.RequestNameplateRedraw();
        }
        ImGui.SameLine();
        ImGui.TextDisabled("（内置斜体自带倾斜；非斜体/中文将用微错位模拟）");

        if (ImGui.TreeNode("字体诊断"))
        {
            if (ImGui.SmallButton("重建字体图集"))
            {
                plateFontManager.RequestAtlasRebuild();
            }
            ImGui.SameLine();
            ImGui.TextDisabled($"当前选中: {p.PlateFontId}");

            var diags = plateFontManager.GetDiagnostics();
            if (ImGui.BeginTable("##FontDiagTable", 5,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("字体 ID", ImGuiTableColumnFlags.WidthStretch, 1.8f);
                ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 54f);
                ImGui.TableSetupColumn("ABC", ImGuiTableColumnFlags.WidthFixed, 34f);
                ImGui.TableSetupColumn("珊瑚", ImGuiTableColumnFlags.WidthFixed, 34f);
                ImGui.TableSetupColumn("详情/异常", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableHeadersRow();

                foreach (var d in diags)
                {
                    ImGui.TableNextRow();

                    ImGui.TableSetColumnIndex(0);
                    ImGui.TextUnformatted(d.Id);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(d.Label);

                    ImGui.TableSetColumnIndex(1);
                    if (d.LoadExceptionMessage != null)
                        ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), "失败");
                    else if (d.Available && d.TryLockOk && !d.ImFontIsNull && d.ImFontIsLoaded)
                        ImGui.TextColored(new Vector4(0.4f, 0.95f, 0.5f, 1f), "就绪");
                    else
                        ImGui.TextColored(new Vector4(1f, 0.8f, 0.35f, 1f), "未就绪");

                    ImGui.TableSetColumnIndex(2);
                    ImGui.TextColored(
                        d.CanRenderAscii ? new Vector4(0.4f, 0.95f, 0.5f, 1f) : new Vector4(0.65f, 0.65f, 0.65f, 1f),
                        d.CanRenderAscii ? "✓" : "✗");

                    ImGui.TableSetColumnIndex(3);
                    ImGui.TextColored(
                        d.CanRenderCjk ? new Vector4(0.4f, 0.95f, 0.5f, 1f) : new Vector4(0.65f, 0.65f, 0.65f, 1f),
                        d.CanRenderCjk ? "✓" : "✗");

                    ImGui.TableSetColumnIndex(4);
                    if (d.LoadExceptionMessage != null)
                    {
                        ImGui.TextColored(new Vector4(1f, 0.55f, 0.55f, 1f), d.LoadExceptionMessage);
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(d.LoadExceptionMessage);
                    }
                    else
                    {
                        ImGui.TextDisabled($"Avail={d.Available} Lock={d.TryLockOk} Loaded={d.ImFontIsLoaded}");
                    }
                }

                ImGui.EndTable();
            }

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private void DrawVectorStyleGrid(NameplateProfile p)
    {
        var styles = CustomPlateRenderer.VectorStyles;
        string selectedId = CustomPlateRenderer.NormalizeVectorStyleId(p.PlateVectorStyleId);

        const int cols = 5;
        const float gap = 6f;
        float availW = MathF.Max(360f, ImGui.GetContentRegionAvail().X);
        float cardW = MathF.Floor((availW - gap * (cols - 1)) / cols);
        float textH = ImGui.GetTextLineHeight();
        float cardH = 38f + textH + 8f;

        var dl = ImGui.GetWindowDrawList();

        for (int i = 0; i < styles.Length; i++)
        {
            if (i % cols != 0)
                ImGui.SameLine(0f, gap);

            var style = styles[i];
            bool selected = string.Equals(selectedId, style.Id, StringComparison.OrdinalIgnoreCase);

            var pos = ImGui.GetCursorScreenPos();
            var size = new Vector2(cardW, cardH);

            ImGui.PushID($"vecstyle_{style.Id}");
            bool clicked = ImGui.InvisibleButton("##vcard", size);
            bool hovered = ImGui.IsItemHovered();
            ImGui.PopID();

            if (clicked)
            {
                p.PlateVectorStyleId = style.Id;
                plugin.RequestNameplateRedraw();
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

            // 上半区留出猫耳/蝴蝶结/云朵外突余量，居中绘制真实矢量缩略图（约 72×22~26 px）
            float thumbW = MathF.Min(72f, MathF.Max(36f, cardW - 14f));
            float thumbH = 22f;
            float thumbX = pos.X + (cardW - thumbW) * 0.5f;
            float thumbY = pos.Y + 11f;
            CustomPlateRenderer.DrawVectorStyleThumbnail(
                dl,
                new Vector2(thumbX, thumbY),
                new Vector2(thumbX + thumbW, thumbY + thumbH),
                style.Id);

            // 底部居中样式标签
            var labelSize = ImGui.CalcTextSize(style.Label);
            float labelX = pos.X + MathF.Max(2f, (cardW - labelSize.X) * 0.5f);
            float labelY = max.Y - textH - 4f;
            uint labelCol = selected ? 0xFFFFFFFFu : 0xDCE8ECF5u;
            dl.AddText(new Vector2(labelX, labelY), labelCol, style.Label);
        }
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

    private void DrawCloudDeleteControls(NameplateProfile p)
    {
        ImGui.TextDisabled("删除服务器上的云端记录（不会清空本地配置；需服务器已部署 delete 协议）。");

        bool hasOwnKey = !string.IsNullOrWhiteSpace(p.PlayerKey);
        ImGui.BeginDisabled(!syncClient.IsConnected || !hasOwnKey || deleteInProgress);
        if (ImGui.Button("删除我当前的云端记录"))
        {
            pendingDeleteKey = p.PlayerKey.Trim();
            deleteFeedback = string.Empty;
        }
        ImGui.EndDisabled();
        if (hasOwnKey && ImGui.IsItemHovered())
            ImGui.SetTooltip($"目标：{p.PlayerKey}");

        ImGui.SetNextItemWidth(MathF.Min(240f, MathF.Max(140f, ImGui.GetContentRegionAvail().X - 130f)));
        ImGui.InputTextWithHint("##DeleteTargetKey", "名字@区服", ref deleteTargetKey, 128);
        ImGui.SameLine();
        ImGui.BeginDisabled(!syncClient.IsConnected || string.IsNullOrWhiteSpace(deleteTargetKey) || deleteInProgress);
        if (ImGui.Button("删除云端记录"))
        {
            pendingDeleteKey = deleteTargetKey.Trim();
            deleteFeedback = string.Empty;
        }
        ImGui.EndDisabled();

        DrawPendingDeleteConfirmBar("sync");

        if (!string.IsNullOrEmpty(deleteFeedback))
        {
            ImGui.TextColored(
                deleteFeedbackIsError ? new Vector4(1f, 0.50f, 0.45f, 1f) : new Vector4(0.4f, 0.95f, 0.5f, 1f),
                deleteFeedback);
        }
    }

    private void DrawPendingDeleteConfirmBar(string idScope)
    {
        if (string.IsNullOrEmpty(pendingDeleteKey))
            return;

        ImGui.PushID($"confirm_del_{idScope}");
        var target = pendingDeleteKey;
        ImGui.TextColored(new Vector4(1f, 0.72f, 0.30f, 1f), $"确认删除云端记录「{target}」？（本地配置不受影响）");
        ImGui.BeginDisabled(deleteInProgress || !syncClient.IsConnected);
        if (ImGui.SmallButton("确认删除"))
        {
            pendingDeleteKey = null;
            ExecuteCloudDelete(target);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.SmallButton("取消"))
        {
            pendingDeleteKey = null;
        }
        ImGui.PopID();
    }

    private void ExecuteCloudDelete(string targetKey)
    {
        deleteInProgress = true;
        deleteFeedback = $"正在删除：{targetKey}…";
        deleteFeedbackIsError = false;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            bool ok = await syncClient.DeleteProfileAsync(targetKey);
            deleteInProgress = false;
            if (ok)
            {
                deleteFeedback = $"已删除：{targetKey}";
                deleteFeedbackIsError = false;
                plugin.RequestNameplateRedraw();
            }
            else
            {
                deleteFeedback = $"删除失败：{targetKey}（超时、未连接或服务端尚未部署 delete 协议）";
                deleteFeedbackIsError = true;
            }
        });
    }

    private void ResetIdentityAndLocalProfile()
    {
        var oldKey = config.MyProfile.PlayerKey;
        config.MyProfile = new NameplateProfile();
        config.MyProfile.Migrate();
        var currentKey = getCurrentLocalPlayerKey();
        if (currentKey != null)
        {
            config.MyProfile.PlayerKey = currentKey;
            config.OwnerContentId = plugin.CurrentContentId;
        }
        else
        {
            config.OwnerContentId = 0;
        }

        pendingMigrateConfirm = false;
        migrateFeedback = string.Empty;
        lastFingerprint = BuildProfileFingerprint(config.MyProfile);
        lastAutoSyncUtc = DateTime.UtcNow;
        syncClient.ClearCache();
        plugin.SaveConfig();
        plugin.RequestNameplateRedraw();

        identityNotice = string.IsNullOrWhiteSpace(oldKey)
            ? "已清空本地配置。请重新设置后保存同步。"
            : $"已清空本地配置并解除与「{oldKey}」的绑定。旧名字的云端记录不会自动删除，如需清理可在「清理云端记录」中删除。";
    }

    private void SaveAndSync()
    {
        string? currentKey = getCurrentLocalPlayerKey();

        // 仅当 PlayerKey 为空时首次绑定；已绑定其他角色时绝不覆盖，也不上传
        if (string.IsNullOrWhiteSpace(config.MyProfile.PlayerKey) && currentKey != null)
        {
            config.MyProfile.PlayerKey = currentKey;
            if (plugin.CurrentContentId != 0)
                config.OwnerContentId = plugin.CurrentContentId;
        }

        bool canUpload = currentKey != null && NameplateService.IsProfileOwner(config.MyProfile, currentKey);
        lastFingerprint = BuildProfileFingerprint(config.MyProfile);
        lastAutoSyncUtc = DateTime.UtcNow;
        plugin.SaveConfig();
        plugin.RequestNameplateRedraw();
        if (canUpload)
        {
            _ = syncClient.PublishProfileAsync(config.MyProfile);
        }
    }
}
