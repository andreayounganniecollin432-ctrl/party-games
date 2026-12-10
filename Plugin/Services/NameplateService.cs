using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using NameplateSync.Models;

namespace NameplateSync.Services;

public class NameplateService : IDisposable
{
    private readonly INamePlateGui namePlateGui;
    private readonly IObjectTable objectTable;
    private readonly IClientState clientState;
    private readonly IGameGui gameGui;
    private readonly ColorHelper colorHelper;
    private readonly StickerManager stickerManager;
    private readonly SyncClient syncClient;
    private readonly Configuration config;

    public NameplateService(
        INamePlateGui namePlateGui,
        IObjectTable objectTable,
        IClientState clientState,
        IGameGui gameGui,
        ColorHelper colorHelper,
        StickerManager stickerManager,
        SyncClient syncClient,
        Configuration config)
    {
        this.namePlateGui = namePlateGui;
        this.objectTable = objectTable;
        this.clientState = clientState;
        this.gameGui = gameGui;
        this.colorHelper = colorHelper;
        this.stickerManager = stickerManager;
        this.syncClient = syncClient;
        this.config = config;

        this.namePlateGui.OnNamePlateUpdate += OnNamePlateUpdate;
    }

    public static string GetPlayerKey(IPlayerCharacter pc)
    {
        var worldName = pc.HomeWorld.ValueNullable?.Name.ExtractText() ?? "Unknown";
        return $"{pc.Name.TextValue}@{worldName}";
    }

    private NameplateProfile? ResolveProfile(IPlayerCharacter pc)
    {
        var key = GetPlayerKey(pc);

        if (objectTable.LocalPlayer != null && pc.EntityId == objectTable.LocalPlayer.EntityId)
        {
            return config.MyProfile.Enabled ? config.MyProfile : null;
        }

        if (!config.ShowOthers)
            return null;

        var remote = syncClient.GetOrRequestProfile(key);
        return remote is { Enabled: true } ? remote : null;
    }

    private void OnNamePlateUpdate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        foreach (var handler in handlers)
        {
            if (handler.NamePlateKind != NamePlateKind.PlayerCharacter)
                continue;

            var pc = handler.PlayerCharacter;
            if (pc == null)
                continue;

            var profile = ResolveProfile(pc);
            if (profile == null)
                continue;

            var displayName = string.IsNullOrWhiteSpace(profile.CustomName)
                ? pc.Name.TextValue
                : profile.CustomName;

            handler.Name = colorHelper.BuildStyledName(
                displayName,
                profile.UseGradient,
                profile.StartColorHex,
                profile.EndColorHex,
                profile.GlowColorHex,
                profile.FlowMode,
                profile.FlowSpeed);
        }
    }

    /// <summary>
    /// 在玩家名牌旁通过 ImGui BackgroundDrawList 绘制猫肉垫等 PNG 贴纸
    /// </summary>
    public void DrawStickersOverlay()
    {
        if (!clientState.IsLoggedIn)
            return;

        var vp = ImGui.GetMainViewport();
        var drawList = ImGui.GetBackgroundDrawList(vp);

        foreach (var obj in objectTable)
        {
            if (obj is not IPlayerCharacter pc)
                continue;

            var profile = ResolveProfile(pc);
            if (profile == null || !profile.EnableSticker)
                continue;

            var tex = stickerManager.GetStickerTexture(profile.StickerId, profile.CustomStickerBase64);
            if (tex == null)
                continue;

            // 角色头顶世界坐标（配合 OffsetY 微调对齐名牌）
            var headWorldPos = pc.Position + new Vector3(0f, 1.55f, 0f);
            if (!gameGui.WorldToScreen(headWorldPos, out var screenPos))
                continue;

            var displayName = string.IsNullOrWhiteSpace(profile.CustomName)
                ? pc.Name.TextValue
                : profile.CustomName;

            // 估算名牌半宽，让贴纸自然贴在 ID 左右两侧（加上主视口偏移 vp.Pos）
            float approxHalfWidth = Math.Max(36f, displayName.Length * 7.5f);
            float size = Math.Clamp(profile.StickerSize, 12f, 64f);
            float cx = vp.Pos.X + screenPos.X;
            float cy = vp.Pos.Y + screenPos.Y + profile.StickerOffsetY;

            if (profile.StickerPos is StickerPosition.Left or StickerPosition.Both)
            {
                var min = new Vector2(cx - approxHalfWidth - size - profile.StickerOffsetX, cy - size * 0.5f);
                drawList.AddImage(tex.Handle, min, min + new Vector2(size, size));
            }

            if (profile.StickerPos is StickerPosition.Right or StickerPosition.Both)
            {
                var min = new Vector2(cx + approxHalfWidth + profile.StickerOffsetX, cy - size * 0.5f);
                drawList.AddImage(tex.Handle, min, min + new Vector2(size, size));
            }
        }
    }

    public void Dispose()
    {
        namePlateGui.OnNamePlateUpdate -= OnNamePlateUpdate;
    }
}
