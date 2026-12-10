using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using NameplateSync.Models;
using NameplateSync.Services;

namespace NameplateSync.Effects;

/// <summary>
/// 名牌叠加层粒子。全部画在 ImGui 的 BackgroundDrawList 上，与字体渲染完全解耦。
/// 每个粒子用确定性哈希取随机数，不用 Random，避免每帧抖动。
/// </summary>
public static class ParticleSystem
{
    public struct EmitContext
    {
        public ImDrawListPtr DrawList;
        /// <summary>名牌中心（ImGui 绝对坐标）</summary>
        public Vector2 Center;
        public float HalfWidth;
        public NameplateProfile Profile;
        public Palette Palette;
        /// <summary>秒</summary>
        public float Time;
    }

    public static void Draw(in EmitContext ctx, ParticleKind kind)
    {
        if (kind == ParticleKind.None) return;

        int count = Math.Clamp(ctx.Profile.SparkleCount, 4, 24);
        float scale = Math.Clamp(ctx.Profile.ParticleScale, 0.5f, 2.0f);

        switch (kind)
        {
            case ParticleKind.Sparkle: DrawSparkle(ctx, count, scale); break;
            case ParticleKind.Dust: DrawDust(ctx, count, scale); break;
            case ParticleKind.Fireflies: DrawFireflies(ctx, count, scale); break;
            case ParticleKind.Bubbles: DrawBubbles(ctx, count, scale); break;
            case ParticleKind.Petals: DrawPetals(ctx, count, scale); break;
            case ParticleKind.Snow: DrawSnow(ctx, count, scale); break;
            case ParticleKind.Embers: DrawEmbers(ctx, count, scale); break;
            case ParticleKind.Orbit: DrawOrbit(ctx, count, scale); break;
            case ParticleKind.Aura: DrawAura(ctx, scale); break;
        }
    }

    // ---------------------------------------------------------------- 各粒子

    private static void DrawSparkle(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        for (int i = 0; i < count; i++)
        {
            float seed = i * 1.6180339f;
            float life = Frac(t * 0.55f + seed);
            float alpha = MathF.Sin(life * MathF.PI);
            if (alpha <= 0.05f) continue;

            float px = ctx.Center.X + MathF.Sin(i * 2.39996f) * (ctx.HalfWidth + 12f)
                       + MathF.Sin(t * 1.5f + seed * 6f) * 3f;
            float py = ctx.Center.Y + 8f - life * 24f + MathF.Cos(i * 3.1f) * 5f;

            var rgb = ColourFor(ctx, i, seed);
            uint col = ToRgba(Vector3.Lerp(rgb, Vector3.One, 0.35f), alpha * 0.95f);

            if (i % 2 == 0)
                DrawFourPointStar(ctx.DrawList, new Vector2(px, py),
                    (3.5f + (i % 3) * 1.5f) * (0.6f + 0.4f * alpha) * scale, col, t * 1.2f + seed);
            else
                ctx.DrawList.AddCircleFilled(new Vector2(px, py),
                    (1.6f + (i % 3) * 0.6f) * scale, col, 8);
        }
    }

    private static void DrawDust(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        for (int i = 0; i < count; i++)
        {
            float seed = Hash01(i, 11);
            float life = Frac(t * 0.18f + seed);
            float alpha = MathF.Sin(life * MathF.PI) * 0.75f;
            if (alpha <= 0.03f) continue;

            float px = ctx.Center.X + (Hash01(i, 21) - 0.5f) * (ctx.HalfWidth * 2f + 24f)
                       + MathF.Sin(t * 0.6f + seed * 9f) * 4f;
            float py = ctx.Center.Y + 14f - life * 34f;

            uint col = ToRgba(ColourFor(ctx, i, seed), alpha);
            ctx.DrawList.AddCircleFilled(new Vector2(px, py), (1.0f + Hash01(i, 31) * 1.2f) * scale, col, 6);
        }
    }

    private static void DrawFireflies(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        for (int i = 0; i < count; i++)
        {
            float seed = Hash01(i, 41);
            float pulse = 0.35f + 0.65f * (0.5f + 0.5f * MathF.Sin(t * 1.4f + seed * 12f));
            if (pulse <= 0.08f) continue;

            float px = ctx.Center.X + MathF.Sin(t * 0.4f + seed * 7f) * (ctx.HalfWidth * 0.9f + 8f);
            float py = ctx.Center.Y + MathF.Sin(t * 0.3f + seed * 11f) * 14f;

            var rgb = Vector3.Lerp(ColourFor(ctx, i, seed), new Vector3(1f, 0.95f, 0.55f), 0.45f);
            var p = new Vector2(px, py);

            ctx.DrawList.AddCircleFilled(p, 3.2f * scale, ToRgba(rgb, pulse * 0.22f), 10);
            ctx.DrawList.AddCircleFilled(p, 1.5f * scale, ToRgba(rgb, pulse), 8);
        }
    }

    private static void DrawBubbles(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        for (int i = 0; i < count; i++)
        {
            float seed = Hash01(i, 51);
            float life = Frac(t * 0.22f + seed);
            float alpha = MathF.Sin(life * MathF.PI) * 0.8f;
            if (alpha <= 0.04f) continue;

            float px = ctx.Center.X + (Hash01(i, 61) - 0.5f) * (ctx.HalfWidth * 2f + 10f)
                       + MathF.Sin(t * 1.8f + seed * 5f) * 5f;
            float py = ctx.Center.Y + 20f - life * 42f;
            float r = (2.4f + Hash01(i, 71) * 3.2f) * scale;

            var rgb = ColourFor(ctx, i, seed);
            var p = new Vector2(px, py);

            ctx.DrawList.AddCircleFilled(p, r, ToRgba(rgb * 0.5f, alpha * 0.18f), 12);
            ctx.DrawList.AddCircle(p, r, ToRgba(Vector3.Lerp(rgb, Vector3.One, 0.5f), alpha), 12, 1.2f);
            ctx.DrawList.AddCircleFilled(new Vector2(px - r * 0.35f, py - r * 0.35f),
                r * 0.22f, ToRgba(Vector3.One, alpha * 0.85f), 6);
        }
    }

    private static void DrawPetals(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        for (int i = 0; i < count; i++)
        {
            float seed = Hash01(i, 81);
            float life = Frac(t * 0.3f + seed);
            float alpha = MathF.Sin(life * MathF.PI) * 0.85f;
            if (alpha <= 0.04f) continue;

            float px = ctx.Center.X + (Hash01(i, 91) - 0.5f) * (ctx.HalfWidth * 2f + 20f)
                       + MathF.Sin(t * 2f + seed * 6f) * 6f;
            float py = ctx.Center.Y - 18f + life * 40f;

            var rgb = Vector3.Lerp(ColourFor(ctx, i, seed), new Vector3(1f, 0.78f, 0.9f), 0.5f);
            uint col = ToRgba(rgb, alpha);
            float r = (2.2f + Hash01(i, 101) * 1.8f) * scale;
            float rot = t * 2.2f + seed * 7f;

            // API 15 没有 AddEllipseFilled，用两个三角拼一片花瓣
            var c = new Vector2(px, py);
            var tip = new Vector2(MathF.Cos(rot), MathF.Sin(rot)) * r;
            var side = new Vector2(-MathF.Sin(rot), MathF.Cos(rot)) * (r * 0.55f);
            ctx.DrawList.AddTriangleFilled(c - tip, c + side, c + tip, col);
            ctx.DrawList.AddTriangleFilled(c - tip, c - side, c + tip, ToRgba(rgb * 0.85f, alpha * 0.9f));
        }
    }

    private static void DrawSnow(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        for (int i = 0; i < count; i++)
        {
            float seed = Hash01(i, 111);
            float life = Frac(t * 0.2f + seed);
            float alpha = MathF.Sin(life * MathF.PI) * 0.9f;
            if (alpha <= 0.05f) continue;

            float px = ctx.Center.X + (Hash01(i, 121) - 0.5f) * (ctx.HalfWidth * 2f + 24f)
                       + MathF.Sin(t * 1.1f + seed * 8f) * 3f;
            float py = ctx.Center.Y - 20f + life * 44f;

            var rgb = Vector3.Lerp(ColourFor(ctx, i, seed), new Vector3(0.9f, 0.97f, 1f), 0.6f);
            ctx.DrawList.AddCircleFilled(new Vector2(px, py),
                (0.9f + Hash01(i, 131) * 1.1f) * scale, ToRgba(rgb, alpha), 6);
        }
    }

    private static void DrawEmbers(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        for (int i = 0; i < count; i++)
        {
            float seed = Hash01(i, 141);
            float life = Frac(t * 0.42f + seed);
            float rise = MathF.Pow(life, 1.6f);
            float alpha = (1f - life) * 0.95f;
            if (alpha <= 0.05f) continue;

            float px = ctx.Center.X + (Hash01(i, 151) - 0.5f) * (ctx.HalfWidth * 2f + 8f)
                       + MathF.Sin(t * 2.6f + seed * 5f) * 4f;
            float py = ctx.Center.Y + 14f - rise * 40f;

            var hot = new Vector3(1f, 0.72f, 0.25f);
            var rgb = Vector3.Lerp(hot, ColourFor(ctx, i, seed), 0.35f) * (1f - life * 0.55f);
            ctx.DrawList.AddCircleFilled(new Vector2(px, py),
                (1.2f + Hash01(i, 161)) * scale * (1f - life * 0.4f), ToRgba(rgb, alpha), 6);
        }
    }

    private static void DrawOrbit(in EmitContext ctx, int count, float scale)
    {
        float t = ctx.Time;
        float a = ctx.HalfWidth + 14f;
        float b = 9f;

        for (int i = 0; i < count; i++)
        {
            float seed = Hash01(i, 171);
            float angle = t * 1.2f + seed * MathF.Tau;
            float r = (1.6f + Hash01(i, 181) * 1.4f) * scale;

            for (int trail = 3; trail >= 0; trail--)
            {
                float ang = angle - trail * 0.12f;
                var p = new Vector2(
                    ctx.Center.X + MathF.Cos(ang) * a,
                    ctx.Center.Y + MathF.Sin(ang) * b);

                float alpha = (1f - trail * 0.25f) * 0.9f;
                uint col = ToRgba(ColourFor(ctx, i, seed), alpha);
                ctx.DrawList.AddCircleFilled(p, r * (1f - trail * 0.18f), col, 8);
            }
        }
    }

    private static void DrawAura(in EmitContext ctx, float scale)
    {
        float t = ctx.Time;
        float breath = 0.5f + 0.5f * MathF.Sin(t * 1.6f);
        float radius = (ctx.HalfWidth + 10f) * (0.92f + 0.16f * breath);
        var rgb = ctx.Palette.SampleAt(t, 1f, 0);

        var centre = ctx.Center;
        ctx.DrawList.AddCircleFilled(centre, radius,
            ToRgba(rgb, 0.05f + 0.05f * breath), 32);
        ctx.DrawList.AddCircle(centre, radius,
            ToRgba(Vector3.Lerp(rgb, Vector3.One, 0.4f), 0.18f + 0.22f * breath), 32,
            (1.4f + breath) * scale);
    }

    // ---------------------------------------------------------------- 工具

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
        dl.AddTriangleFilled(pts[0], pts[1], pts[7], color);
        dl.AddTriangleFilled(pts[2], pts[3], pts[1], color);
        dl.AddTriangleFilled(pts[4], pts[5], pts[3], color);
        dl.AddTriangleFilled(pts[6], pts[7], pts[5], color);
        dl.AddQuadFilled(pts[1], pts[3], pts[5], pts[7], color);
    }

    private static Vector3 ColourFor(in EmitContext ctx, int index, float seed)
    {
        if (ctx.Profile.ParticleFollowPalette)
            return ctx.Palette.SampleAt(ctx.Time * 0.6f, 1f, index, 6f);

        return ColorHelper.HexToVector3(
            string.IsNullOrWhiteSpace(ctx.Profile.StartColorHex) ? "#FF9EBB" : ctx.Profile.StartColorHex);
    }

    private static uint ToRgba(Vector3 rgb, float alpha)
    {
        byte r = (byte)Math.Clamp((int)(rgb.X * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)(rgb.Y * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)(rgb.Z * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)(alpha * 255f), 0, 255);
        return (uint)((a << 24) | (b << 16) | (g << 8) | r);
    }

    private static float Frac(float v) => v - MathF.Floor(v);

    private static float Hash01(int i, int salt)
    {
        unchecked
        {
            uint x = (uint)(i * 73856093) ^ (uint)(salt * 19349663);
            x ^= x >> 13;
            x *= 0x85ebca6b;
            x ^= x >> 16;
            return (x & 0xFFFFFF) / (float)0x1000000;
        }
    }
}
