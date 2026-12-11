using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.UI;
using NameplateSync.Effects;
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
    private readonly StickerManager stickerManager;
    private readonly SyncClient syncClient;
    private readonly Configuration config;
    private readonly IFontHandle? italicFontHandle;

    /// <summary>当前视野内是否存在使用动画特效的玩家名牌。</summary>
    public bool HasAnimatedProfile { get; private set; }

    public NameplateService(
        INamePlateGui namePlateGui,
        IObjectTable objectTable,
        IClientState clientState,
        IGameGui gameGui,
        StickerManager stickerManager,
        SyncClient syncClient,
        Configuration config,
        IFontHandle? italicFontHandle = null)
    {
        this.namePlateGui = namePlateGui;
        this.objectTable = objectTable;
        this.clientState = clientState;
        this.gameGui = gameGui;
        this.stickerManager = stickerManager;
        this.syncClient = syncClient;
        this.config = config;
        this.italicFontHandle = italicFontHandle;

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

            bool isLocal = objectTable.LocalPlayer != null && pc.EntityId == objectTable.LocalPlayer.EntityId;

            // 只有当自绘铭牌确实能画出来时才隐藏原生名字。
            // 否则一旦锚点投影失败，玩家会「名字没了、牌也没画」两头落空。
            if (isLocal && config.EnableCustomPlate && TryGetLocalPlateAnchor(pc, out _))
            {
                handler.Name = SeString.Empty;
                continue;
            }

            var profile = ResolveProfile(pc);
            if (profile == null)
                continue;

            if (profile.EffectId < 0)
                profile.Migrate();

            if (EffectRenderer.IsAnimated(profile))
                HasAnimatedProfile = true;

            var displayName = string.IsNullOrWhiteSpace(profile.CustomName)
                ? pc.Name.TextValue
                : profile.CustomName;

            var palette = PalettePresets.Resolve(profile);
            handler.Name = EffectRenderer.Build(displayName, profile, palette);
        }
    }

    /// <summary>
    /// 在玩家名牌旁通过 ImGui BackgroundDrawList 绘制猫肉垫等 PNG 贴纸
    /// </summary>
    public void DrawStickersOverlay()
    {
        if (!clientState.IsLoggedIn)
        {
            HasAnimatedProfile = false;
            return;
        }

        var vp = ImGui.GetMainViewport();
        var drawList = ImGui.GetBackgroundDrawList(vp);
        bool hasAnimated = false;
        var localPlayer = objectTable.LocalPlayer;
        bool drewCustomPlate = false;

        foreach (var obj in objectTable)
        {
            if (obj is not IPlayerCharacter pc)
                continue;

            bool isLocal = localPlayer != null && pc.EntityId == localPlayer.EntityId;
            if (isLocal && config.EnableCustomPlate && !drewCustomPlate)
            {
                drewCustomPlate = true;
                DrawLocalCustomPlate(drawList, pc);
            }

            var profile = ResolveProfile(pc);
            if (profile == null)
                continue;

            if (profile.EffectId < 0)
                profile.Migrate();

            if (!(isLocal && config.EnableCustomPlate) && EffectRenderer.IsAnimated(profile))
                hasAnimated = true;

            bool showParticles = profile.ParticleKindId > 0;
            if (!profile.EnableSticker && !showParticles)
                continue;

            var tex = profile.EnableSticker
                ? stickerManager.GetStickerTexture(profile.StickerId, profile.CustomStickerBase64)
                : null;

            // 优先直接读取游戏原生 AddonNamePlate 的真实屏幕坐标与宽度（转动视角零偏移）；
            // 仅当节点刚创建且尚未初始化位置（ScreenX==0 && ScreenY==0）时允许短时 WorldToScreen 兜底。
            if (!TryGetNamePlateScreenCenter(pc.EntityId, vp, out var npCenter, out var realHalfW, out var allowFallback))
            {
                if (!allowFallback)
                    continue;

                var headWorldPos = pc.Position + new Vector3(0f, 1.55f, 0f);
                if (!gameGui.WorldToScreen(headWorldPos, out npCenter))
                    continue;
                realHalfW = Math.Clamp(profile.OverlayHalfWidth, 16f, 200f);
            }

            float halfWidth = realHalfW;
            float size = Math.Clamp(profile.StickerSize, 12f, 64f);
            // npCenter 已是 ImGui 绝对坐标（AtkRes 分支已加 vp.Pos，WorldToScreen 自带 vp.Pos）
            float cx = npCenter.X + profile.OverlayOffsetX;
            float cy = npCenter.Y + profile.StickerOffsetY;

            // 粒子：独立于字体特效，按 ParticleKindId 选样式
            if (profile.ParticleKindId > 0)
            {
                ParticleSystem.Draw(new ParticleSystem.EmitContext
                {
                    DrawList = drawList,
                    Center = new Vector2(cx, cy),
                    HalfWidth = halfWidth,
                    Profile = profile,
                    Palette = PalettePresets.Resolve(profile),
                    Time = EffectClock.ElapsedMs / 1000f,
                }, (ParticleKind)profile.ParticleKindId);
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

        HasAnimatedProfile = hasAnimated;
    }

    /// <summary>
    /// 找本地玩家自定义铭牌可用的屏幕锚点。
    /// 从头顶往下试几个高度（不同种族/坐骑身高不同），并要求投影结果落在视口内 ——
    /// 否则「投影成功但画在屏幕外」也会让玩家看不到任何东西。
    /// </summary>
    private bool TryGetLocalPlateAnchor(IPlayerCharacter pc, out Vector2 anchor)
    {
        anchor = default;

        var vp = ImGui.GetMainViewport();
        float vpLeft = vp.Pos.X;
        float vpTop = vp.Pos.Y;
        float vpRight = vp.Pos.X + vp.Size.X;
        float vpBottom = vp.Pos.Y + vp.Size.Y;

        // 名牌大致在头顶 1.5~1.9 米；从高到低试，坐骑/矮个子也能命中
        Span<float> heights = [1.9f, 1.75f, 1.6f, 1.45f, 1.2f];

        foreach (var height in heights)
        {
            var worldPos = pc.Position + new Vector3(0f, height, 0f);
            if (!gameGui.WorldToScreen(worldPos, out var pos))
                continue;

            if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y))
                continue;

            // 留一点余量：铭牌本身有宽度，中心贴边时仍然可以画
            const float margin = 120f;
            if (pos.X < vpLeft - margin || pos.Y < vpTop - margin
                || pos.X > vpRight + margin || pos.Y > vpBottom + margin)
                continue;

            anchor = pos;
            return true;
        }

        return false;
    }

    private void DrawLocalCustomPlate(ImDrawListPtr drawList, IPlayerCharacter pc)
    {
        if (!TryGetLocalPlateAnchor(pc, out var anchorPos))
            return;

        var displayName = string.IsNullOrWhiteSpace(config.MyProfile.CustomName)
            ? pc.Name.TextValue
            : config.MyProfile.CustomName;

        CustomPlateRenderer.Draw(drawList, anchorPos, displayName, config, italicFontHandle);
    }

    private unsafe bool TryGetNamePlateScreenCenter(
        uint entityId,
        ImGuiViewportPtr vp,
        out Vector2 center,
        out float halfWidth,
        out bool allowFallback)
    {
        center = Vector2.Zero;
        halfWidth = 48f;
        allowFallback = false;

        var addonPtr = gameGui.GetAddonByName("NamePlate", 1);
        if (addonPtr.IsNull) return false;

        var addon = (AddonNamePlate*)addonPtr.Address;
        var rapture = RaptureAtkModule.Instance();
        if (addon == null || rapture == null) return false;

        float addonScale = addon->Scale;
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
            if (nameText == null || !nameText->AtkResNode.IsVisible())
                return false;

            float screenX = nameText->AtkResNode.ScreenX;
            float screenY = nameText->AtkResNode.ScreenY;

            // 节点刚创建时 ScreenX/ScreenY 可能尚未写入，允许短暂兜底 1~2 帧
            if (screenX == 0f && screenY == 0f)
            {
                allowFallback = true;
                return false;
            }

            // 以客户区坐标相对 MainViewport.Size 做单轴越界判断（||），避免多屏 vp.Pos 偏移误杀
            var size = vp.Size;
            if (size.X <= 0f || size.Y <= 0f ||
                float.IsNaN(screenX) || float.IsNaN(screenY) ||
                screenX < -size.X || screenY < -size.Y ||
                screenX > size.X * 2f || screenY > size.Y * 2f)
            {
                return false;
            }

            float nx = screenX + vp.Pos.X;
            float ny = screenY + vp.Pos.Y;

            // 宽度优先采用游戏算好的 npObj.TextW，再乘累计缩放（含 addon->Scale）
            float textW = npObj.TextW > 0 ? npObj.TextW : nameText->AtkResNode.Width;
            float scaleX = addonScale * root->AtkResNode.ScaleX * nameText->AtkResNode.ScaleX;
            float scaleY = addonScale * root->AtkResNode.ScaleY * nameText->AtkResNode.ScaleY;
            float nw = textW * scaleX;
            float nh = nameText->AtkResNode.Height * scaleY;

            center = new Vector2(nx + nw * 0.5f, ny + nh * 0.5f);
            halfWidth = Math.Max(16f, nw * 0.5f);
            return true;
        }

        return false;
    }

    private static uint ToImColor(Vector3 rgb, float alpha)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.X, 0f, 1f) * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Y, 0f, 1f) * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Z, 0f, 1f) * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(alpha, 0f, 1f) * 255f), 0, 255);
        return (uint)((a << 24) | (b << 16) | (g << 8) | r);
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
        double tSec = EffectClock.Seconds * Math.Clamp(profile.FlowSpeed, 0.2f, 3.0f);
        float t = (float)tSec;
        var startRgb = ColorHelper.HexToVector3(profile.StartColorHex);
        var endRgb = ColorHelper.HexToVector3(profile.EndColorHex);
        bool isRainbow = EffectRenderer.NormalizeEffect(profile.EffectId) == TextEffect.Rainbow;

        // 均匀分布在 ID 周围的闪烁四角星光粒子 + 微光光尘
        int count = Math.Clamp(profile.SparkleCount, 4, 24);
        for (int i = 0; i < count; i++)
        {
            float seed = i * 1.6180339f;
            float life = (float)((tSec * 0.55 + seed) % 1.0);
            float alpha = MathF.Sin(life * MathF.PI);
            if (alpha <= 0.05f) continue;

            // 使用 Sin 保证左右对称均匀分布
            float xNorm = MathF.Sin(i * 2.39996f);
            float px = cx + xNorm * (halfW + 12f) + MathF.Sin(t * 1.5f + seed * 6f) * 3f;
            float py = cy + 8f - life * 24f + MathF.Cos(i * 3.1f) * 5f;

            var starRgb = isRainbow
                ? PaletteUtil.HsvToRgb((float)(tSec * 0.3 + seed * 0.4), 0.65f, 1f)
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
