using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.UI;
using NameplateSync.Models;

namespace NameplateSync.Services;

public class NameplateService : IDisposable
{
    /// <summary>AddonNamePlate 里固定的名牌对象槽位数。</summary>
    private const int NumNamePlateObjects = 100;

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
            if (profile == null || (!profile.EnableSticker && !(profile.EnableFancyFx && profile.FlowMode > 0)))
                continue;

            var tex = profile.EnableSticker
                ? stickerManager.GetStickerTexture(profile.StickerId, profile.CustomStickerBase64)
                : null;

            // 优先直接读取游戏原生 AddonNamePlate 的真实屏幕坐标与宽度（转动视角零偏移）
            if (!TryGetNamePlateScreenCenter(pc.EntityId, out var npCenter, out var realHalfW))
            {
                var headWorldPos = pc.Position + new Vector3(0f, 1.55f, 0f);
                if (!gameGui.WorldToScreen(headWorldPos, out npCenter))
                    continue;
                realHalfW = Math.Clamp(profile.OverlayHalfWidth, 16f, 200f);
            }

            float halfWidth = realHalfW;
            float size = Math.Clamp(profile.StickerSize, 12f, 64f);
            float cx = vp.Pos.X + npCenter.X + profile.OverlayOffsetX;
            float cy = vp.Pos.Y + npCenter.Y + profile.StickerOffsetY;

            // 仅保留星光粒子特效（去除中间长方块底纹）
            if (profile.EnableFancyFx && profile.FlowMode > 0)
            {
                DrawSparklesFx(drawList, cx, cy, halfWidth, profile);
            }

            if (profile.EnableSticker && tex != null)
            {
                if (profile.StickerPos is StickerPosition.Left or StickerPosition.Both)
                {
                    var min = new Vector2(cx - halfWidth - size - profile.StickerOffsetX, cy - size * 0.5f);
                    drawList.AddImage(tex.Handle, min, min + new Vector2(size, size));
                }

                if (profile.StickerPos is StickerPosition.Right or StickerPosition.Both)
                {
                    var min = new Vector2(cx + halfWidth + profile.StickerOffsetX, cy - size * 0.5f);
                    drawList.AddImage(tex.Handle, min, min + new Vector2(size, size));
                }
            }
        }
    }

    private unsafe bool TryGetNamePlateScreenCenter(uint entityId, out Vector2 center, out float halfWidth)
    {
        center = Vector2.Zero;
        halfWidth = 48f;

        var addonPtr = gameGui.GetAddonByName("NamePlate", 1);
        if (addonPtr.IsNull) return false;

        var addon = (AddonNamePlate*)addonPtr.Address;
        var rapture = RaptureAtkModule.Instance();
        if (addon == null || rapture == null) return false;

        float scale = addon->Scale;
        var infoSpan = rapture->NamePlateInfoEntries;
        // NamePlateObjectArray 是 NamePlateObject*（固定 100 个槽位），不是 span，
        // 所以这里不能取 .Length；用槽位数上限跟信息条数取小。
        var npArray = addon->NamePlateObjectArray;
        if (npArray == null) return false;
        int count = Math.Min(infoSpan.Length, NumNamePlateObjects);

        for (int i = 0; i < count; i++)
        {
            if (infoSpan[i].ObjectId.ObjectId != entityId)
                continue;

            var npObj = npArray[i];
            var root = npObj.RootComponentNode;
            if (root == null || !root->AtkResNode.IsVisible())
                return false;

            var nameText = npObj.NameText;
            if (nameText != null && nameText->AtkResNode.IsVisible())
            {
                float nx = (root->AtkResNode.X + nameText->AtkResNode.X) * scale;
                float ny = (root->AtkResNode.Y + nameText->AtkResNode.Y) * scale;
                float nw = nameText->AtkResNode.Width * scale;
                float nh = nameText->AtkResNode.Height * scale;
                center = new Vector2(nx + nw * 0.5f, ny + nh * 0.5f);
                halfWidth = Math.Max(16f, nw * 0.5f);
                return true;
            }

            float rx = root->AtkResNode.X * scale;
            float ry = root->AtkResNode.Y * scale;
            float rw = root->AtkResNode.Width * scale;
            float rh = root->AtkResNode.Height * scale;
            center = new Vector2(rx + rw * 0.5f, ry + rh * 0.5f);
            halfWidth = Math.Max(16f, rw * 0.5f);
            return true;
        }

        return false;
    }

    private static uint ToImColor(Vector3 rgb, float alpha)
    {
        byte r = (byte)Math.Clamp((int)(rgb.X * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)(rgb.Y * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)(rgb.Z * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)(alpha * 255f), 0, 255);
        return (uint)((a << 24) | (b << 16) | (g << 8) | r);
    }

    private static Vector3 Hsv(float h, float s, float v)
    {
        h = ((h % 1f) + 1f) % 1f;
        float c = v * s;
        float x = c * (1f - MathF.Abs((h * 6f) % 2f - 1f));
        float m = v - c;
        Vector3 rgb = (h * 6f) switch
        {
            < 1f => new Vector3(c, x, 0),
            < 2f => new Vector3(x, c, 0),
            < 3f => new Vector3(0, c, x),
            < 4f => new Vector3(0, x, c),
            < 5f => new Vector3(x, 0, c),
            _ => new Vector3(c, 0, x),
        };
        return rgb + new Vector3(m, m, m);
    }

    private static void DrawFourPointStar(ImDrawListPtr dl, Vector2 center, float radius, uint color, float rot)
    {
        float inner = radius * 0.28f;
        Span<Vector2> pts = stackalloc Vector2[8];
        for (int i = 0; i < 8; i++)
        {
            float ang = rot + i * (MathF.PI / 4f);
            float r = (i % 2 == 0) ? radius : inner;
            pts[i] = new Vector2(center.X + MathF.Cos(ang) * r, center.Y + MathF.Sin(ang) * r);
        }
        // 画十字菱形星芒
        dl.AddTriangleFilled(pts[0], pts[1], pts[7], color);
        dl.AddTriangleFilled(pts[2], pts[3], pts[1], color);
        dl.AddTriangleFilled(pts[4], pts[5], pts[3], color);
        dl.AddTriangleFilled(pts[6], pts[7], pts[5], color);
        dl.AddQuadFilled(pts[1], pts[3], pts[5], pts[7], color);
    }

    private static void DrawSparklesFx(ImDrawListPtr dl, float cx, float cy, float halfW, NameplateProfile profile)
    {
        float t = (float)(Environment.TickCount64 / 1000.0) * Math.Clamp(profile.FlowSpeed, 0.2f, 3.0f);
        var startRgb = ColorHelper.HexToVector3(profile.StartColorHex);
        var endRgb = ColorHelper.HexToVector3(profile.EndColorHex);

        // 均匀分布在 ID 周围的闪烁四角星光粒子 + 微光光尘
        int count = Math.Clamp(profile.SparkleCount, 4, 24);
        for (int i = 0; i < count; i++)
        {
            float seed = i * 1.6180339f;
            float life = (t * 0.55f + seed) % 1.0f;
            float alpha = MathF.Sin(life * MathF.PI);
            if (alpha <= 0.05f) continue;

            // 使用 Sin 保证左右对称均匀分布
            float xNorm = MathF.Sin(i * 2.39996f);
            float px = cx + xNorm * (halfW + 12f) + MathF.Sin(t * 1.5f + seed * 6f) * 3f;
            float py = cy + 8f - life * 24f + MathF.Cos(i * 3.1f) * 5f;

            var starRgb = profile.FlowMode == 2
                ? Hsv(t * 0.3f + seed * 0.4f, 0.65f, 1f)
                : Vector3.Lerp(startRgb, endRgb, (seed * 2.3f) % 1.0f);

            starRgb = Vector3.Lerp(starRgb, Vector3.One, 0.35f);

            if (i % 2 == 0)
            {
                float radius = (3.5f + (i % 3) * 1.5f) * (0.6f + 0.4f * alpha);
                DrawFourPointStar(dl, new Vector2(px, py), radius, ToImColor(starRgb, alpha * 0.95f), t * 1.2f + seed);
            }
            else
            {
                float r = 1.6f + (i % 3) * 0.6f;
                dl.AddCircleFilled(new Vector2(px, py), r, ToImColor(starRgb, alpha * 0.85f), 8);
            }
        }
    }

    public void Dispose()
    {
        namePlateGui.OnNamePlateUpdate -= OnNamePlateUpdate;
    }
}
