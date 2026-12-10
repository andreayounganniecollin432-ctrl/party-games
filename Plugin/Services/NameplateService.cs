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
            if (profile == null || (!profile.EnableSticker && !(profile.EnableFancyFx && profile.FlowMode > 0)))
                continue;

            var tex = profile.EnableSticker
                ? stickerManager.GetStickerTexture(profile.StickerId, profile.CustomStickerBase64)
                : null;

            // 角色头顶世界坐标（配合 OffsetY 微调对齐名牌）
            var headWorldPos = pc.Position + new Vector3(0f, 1.55f, 0f);
            if (!gameGui.WorldToScreen(headWorldPos, out var screenPos))
                continue;

            var displayName = string.IsNullOrWhiteSpace(profile.CustomName)
                ? pc.Name.TextValue
                : profile.CustomName;

            // 估算名牌半宽，让贴纸与华丽特效自然贴合 ID 区域（加上主视口偏移 vp.Pos）
            float approxHalfWidth = Math.Max(40f, displayName.Length * 8.0f);
            float size = Math.Clamp(profile.StickerSize, 12f, 64f);
            float cx = vp.Pos.X + screenPos.X;
            float cy = vp.Pos.Y + screenPos.Y + profile.StickerOffsetY;

            // 华丽炫彩特效：呼吸光晕 + 扫光流光 + 闪烁四角星光粒子
            if (profile.EnableFancyFx && profile.FlowMode > 0)
            {
                DrawFancyNameplateFx(drawList, cx, cy, approxHalfWidth, profile);
            }

            if (profile.EnableSticker && tex != null)
            {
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

    private static void DrawFancyNameplateFx(ImDrawListPtr dl, float cx, float cy, float halfW, NameplateProfile profile)
    {
        float t = (float)(Environment.TickCount64 / 1000.0) * Math.Clamp(profile.FlowSpeed, 0.2f, 3.0f);
        var startRgb = ColorHelper.HexToVector3(profile.StartColorHex);
        var endRgb = ColorHelper.HexToVector3(profile.EndColorHex);

        // 1. 多层霓虹呼吸光晕底纹
        float pulse = 0.75f + 0.25f * MathF.Sin(t * 2.6f);
        var leftRgb = profile.FlowMode == 2 ? Hsv(t * 0.25f, 0.85f, 1f) : Vector3.Lerp(startRgb, endRgb, 0.5f + 0.5f * MathF.Sin(t * 1.4f));
        var rightRgb = profile.FlowMode == 2 ? Hsv(t * 0.25f + 0.35f, 0.85f, 1f) : Vector3.Lerp(endRgb, startRgb, 0.5f + 0.5f * MathF.Sin(t * 1.4f));

        var pMin = new Vector2(cx - halfW - 14f, cy - 14f);
        var pMax = new Vector2(cx + halfW + 14f, cy + 14f);
        dl.AddRectFilledMultiColor(
            pMin, pMax,
            ToImColor(leftRgb, 0.16f * pulse),
            ToImColor(rightRgb, 0.16f * pulse),
            ToImColor(rightRgb, 0.04f * pulse),
            ToImColor(leftRgb, 0.04f * pulse));

        // 底部流光光带（细长霓虹下划线）
        float lineY = cy + 12f;
        dl.AddRectFilledMultiColor(
            new Vector2(cx - halfW - 6f, lineY),
            new Vector2(cx + halfW + 6f, lineY + 2.5f),
            ToImColor(leftRgb, 0.85f),
            ToImColor(rightRgb, 0.85f),
            ToImColor(rightRgb, 0.85f),
            ToImColor(leftRgb, 0.85f));

        // 2. 扫光流光高光条（周期性从左向右扫过）
        float sweepCycle = (t * 0.65f) % 1.6f;
        if (sweepCycle < 1.0f)
        {
            float sx = (cx - halfW - 10f) + sweepCycle * ((halfW + 10f) * 2f);
            var sweepCol = ToImColor(new Vector3(1f, 1f, 1f), 0.38f * MathF.Sin(sweepCycle * MathF.PI));
            dl.AddQuadFilled(
                new Vector2(sx - 6f, cy - 12f),
                new Vector2(sx + 6f, cy - 12f),
                new Vector2(sx - 2f, cy + 12f),
                new Vector2(sx - 14f, cy + 12f),
                sweepCol);
        }

        // 3. 闪烁飘浮的四角星光粒子 + 微光光尘
        int count = Math.Clamp(profile.SparkleCount, 4, 24);
        for (int i = 0; i < count; i++)
        {
            float seed = i * 1.6180339f;
            float life = (t * 0.55f + seed) % 1.0f;
            float alpha = MathF.Sin(life * MathF.PI); // 渐入渐出
            if (alpha <= 0.05f) continue;

            float xNorm = ((seed * 3.7f) % 2.0f) - 1.0f;
            float px = cx + xNorm * (halfW + 16f) + MathF.Sin(t * 1.5f + seed * 6f) * 4f;
            float py = cy + 10f - life * 28f + MathF.Cos(seed * 9f) * 6f;

            var starRgb = profile.FlowMode == 2
                ? Hsv(t * 0.3f + seed * 0.4f, 0.65f, 1f)
                : Vector3.Lerp(startRgb, endRgb, (seed * 2.3f) % 1.0f);

            // 混合一点纯白让星光更闪耀
            starRgb = Vector3.Lerp(starRgb, Vector3.One, 0.35f);

            if (i % 2 == 0)
            {
                float radius = (3.5f + (i % 3) * 1.6f) * (0.6f + 0.4f * alpha);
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
