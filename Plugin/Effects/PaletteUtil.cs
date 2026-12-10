using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using NameplateSync.Services;

namespace NameplateSync.Effects;

public static class PaletteUtil
{
    public static uint ToRgba((byte R, byte G, byte B) c) =>
        ((uint)0xFF << 24) | ((uint)c.B << 16) | ((uint)c.G << 8) | c.R;

    public static uint ToRgba(Vector3 rgb)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.X, 0f, 1f) * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Y, 0f, 1f) * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Z, 0f, 1f) * 255f), 0, 255);
        return ((uint)0xFF << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
    }

    public static Vector3 Lerp(Vector3 a, Vector3 b, float t)
        => a + (b - a) * Math.Clamp(t, 0f, 1f);

    public static (float H, float S, float V) RgbToHsv(Vector3 rgb)
    {
        float r = Math.Clamp(rgb.X, 0f, 1f);
        float g = Math.Clamp(rgb.Y, 0f, 1f);
        float b = Math.Clamp(rgb.Z, 0f, 1f);

        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float delta = max - min;

        float h = 0f;
        if (delta > 1e-6f)
        {
            if (max == r)
                h = ((g - b) / delta) % 6f;
            else if (max == g)
                h = (b - r) / delta + 2f;
            else
                h = (r - g) / delta + 4f;

            h /= 6f;
            if (h < 0f) h += 1f;
        }

        float s = max > 1e-6f ? delta / max : 0f;
        return (h, s, max);
    }

    public static Vector3 HsvToRgb(float h, float s, float v)
    {
        h = ((h % 1f) + 1f) % 1f;
        s = Math.Clamp(s, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);

        float c = v * s;
        float x = c * (1f - MathF.Abs((h * 6f) % 2f - 1f));
        float m = v - c;
        Vector3 rgb = (h * 6f) switch
        {
            < 1f => new Vector3(c, x, 0f),
            < 2f => new Vector3(x, c, 0f),
            < 3f => new Vector3(0f, c, x),
            < 4f => new Vector3(0f, x, c),
            < 5f => new Vector3(x, 0f, c),
            _ => new Vector3(c, 0f, x),
        };
        return rgb + new Vector3(m, m, m);
    }

    /// <summary>HSV 插值，避免颜色穿灰（彩虹类特效用这个）。</summary>
    public static Vector3 LerpHue(Vector3 a, Vector3 b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        var (h1, s1, v1) = RgbToHsv(a);
        var (h2, s2, v2) = RgbToHsv(b);

        if (s1 <= 1e-5f) h1 = h2;
        else if (s2 <= 1e-5f) h2 = h1;

        float dh = h2 - h1;
        if (dh > 0.5f) dh -= 1f;
        else if (dh < -0.5f) dh += 1f;

        float h = ((h1 + dh * t) % 1f + 1f) % 1f;
        float s = s1 + (s2 - s1) * t;
        float v = v1 + (v2 - v1) * t;
        return HsvToRgb(h, s, v);
    }

    public static Palette BuildFromStops(IReadOnlyList<ColourStop> stops, int steps = Palette.DefaultSteps, string name = "Custom")
    {
        steps = Math.Max(2, steps);
        var colours = new byte[steps, 3];

        if (stops == null || stops.Count == 0)
        {
            FillSolid(colours, Vector3.One);
            return new Palette(name, colours);
        }

        if (stops.Count == 1)
        {
            FillSolid(colours, stops[0].Colour);
            return new Palette(name, colours);
        }

        var sorted = new List<ColourStop>(stops.Count);
        for (int i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            sorted.Add(new ColourStop(Math.Clamp(s.Position, 0f, 1f), s.Colour));
        }
        sorted.Sort(static (x, y) => x.Position.CompareTo(y.Position));

        bool closedAtEnds = sorted[0].Position <= 0.001f && sorted[^1].Position >= 0.999f;

        for (int i = 0; i < steps; i++)
        {
            float t = closedAtEnds ? i / (float)(steps - 1) : i / (float)steps;
            var rgb = SampleStops(sorted, t);
            WriteByte(colours, i, rgb);
        }

        return new Palette(name, colours);
    }

    /// <summary>生成 a → b → a 的无缝往返色带（Honorific 风格，首尾同色，用于 Wave/Pulse）。</summary>
    public static Palette BuildTwoColour(Vector3 a, Vector3 b, int steps = Palette.DefaultSteps)
    {
        var stops = new ColourStop[]
        {
            new(0.00f, a),
            new(0.15f, a),
            new(0.35f, b),
            new(0.66f, b),
            new(0.85f, a),
        };
        return BuildFromStops(stops, steps, "TwoColour");
    }

    public static Palette BuildRainbow(int steps = Palette.DefaultSteps, float saturation = 0.72f, float value = 1f)
    {
        steps = Math.Max(2, steps);
        var colours = new byte[steps, 3];
        for (int i = 0; i < steps; i++)
        {
            var rgb = HsvToRgb((float)i / steps, saturation, value);
            WriteByte(colours, i, rgb);
        }
        return new Palette("Rainbow", colours);
    }

    public static string EncodeStop(ColourStop s)
        => $"{ColorHelper.Vector3ToHex(s.Colour)}@{MathF.Round(Math.Clamp(s.Position, 0f, 1f) * 100f):0}";

    public static ColourStop DecodeStop(string raw, int index, int total)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            float fallbackPos = index / (float)Math.Max(1, total - 1);
            return new ColourStop(fallbackPos, Vector3.One);
        }

        var trimmed = raw.Trim();
        var at = trimmed.LastIndexOf('@');
        var hex = at > 0 ? trimmed[..at] : trimmed;
        var pos = at > 0 && float.TryParse(trimmed[(at + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? Math.Clamp(v / 100f, 0f, 1f)
            : index / (float)Math.Max(1, total - 1);
        return new ColourStop(pos, ColorHelper.HexToVector3(hex));
    }

    public static ulong ComputeHash(byte[,] colours)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong hash = offsetBasis;
        int len = colours.GetLength(0);
        hash ^= (uint)len;
        hash *= prime;

        for (int i = 0; i < len; i++)
        {
            hash ^= colours[i, 0];
            hash *= prime;
            hash ^= colours[i, 1];
            hash *= prime;
            hash ^= colours[i, 2];
            hash *= prime;
        }
        return hash;
    }

    private static Vector3 SampleStops(List<ColourStop> sorted, float t)
    {
        int count = sorted.Count;
        if (t < sorted[0].Position)
        {
            float p0 = sorted[^1].Position - 1f;
            float p1 = sorted[0].Position;
            float span = p1 - p0;
            float localT = span > 1e-6f ? (t - p0) / span : 1f;
            return Lerp(sorted[^1].Colour, sorted[0].Colour, localT);
        }

        for (int k = 0; k < count - 1; k++)
        {
            if (t <= sorted[k + 1].Position)
            {
                float span = sorted[k + 1].Position - sorted[k].Position;
                float localT = span > 1e-6f ? (t - sorted[k].Position) / span : 1f;
                return Lerp(sorted[k].Colour, sorted[k + 1].Colour, localT);
            }
        }

        float wrapP0 = sorted[^1].Position;
        float wrapP1 = sorted[0].Position + 1f;
        float wrapSpan = wrapP1 - wrapP0;
        float wrapLocalT = wrapSpan > 1e-6f ? (t - wrapP0) / wrapSpan : 0f;
        return Lerp(sorted[^1].Colour, sorted[0].Colour, wrapLocalT);
    }

    private static void FillSolid(byte[,] colours, Vector3 rgb)
    {
        int len = colours.GetLength(0);
        for (int i = 0; i < len; i++)
            WriteByte(colours, i, rgb);
    }

    private static void WriteByte(byte[,] colours, int index, Vector3 rgb)
    {
        colours[index, 0] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.X, 0f, 1f) * 255f), 0, 255);
        colours[index, 1] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Y, 0f, 1f) * 255f), 0, 255);
        colours[index, 2] = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(rgb.Z, 0f, 1f) * 255f), 0, 255);
    }
}
