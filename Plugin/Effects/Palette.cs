using System;
using System.Collections.Generic;
using System.Numerics;

namespace NameplateSync.Effects;

/// <summary>色带：一串 RGB，循环使用（首尾应同色，保证流动无缝）。</summary>
public sealed class Palette
{
    public const int DefaultSteps = 64;

    public string Name { get; init; }
    public byte[,] Colours { get; }
    public ulong ContentHash { get; }

    public Palette(string name, byte[,] colours)
    {
        if (colours == null) throw new ArgumentNullException(nameof(colours));
        if (colours.GetLength(0) < 2) throw new ArgumentException("色带至少 2 格", nameof(colours));
        if (colours.GetLength(1) != 3) throw new ArgumentException("色带第二维必须为 3 (RGB)", nameof(colours));

        Name = string.IsNullOrWhiteSpace(name) ? "Custom" : name;
        Colours = colours;
        ContentHash = PaletteUtil.ComputeHash(colours);
    }

    public int Length => Colours.GetLength(0);

    public (byte R, byte G, byte B) At(int index)
    {
        var i = Mod(index, Length);
        return (Colours[i, 0], Colours[i, 1], Colours[i, 2]);
    }

    public uint RgbaAt(int index) => PaletteUtil.ToRgba(At(index));

    /// <summary>
    /// 连续取色：把时间相位映射到色带上的浮点位置，再对相邻两格线性插值。
    /// </summary>
    /// <param name="seconds">EffectClock.Seconds</param>
    /// <param name="speed">速度倍率 0.1~5.0</param>
    /// <param name="charOffset">字符偏移。Wave 传字符下标 i，Pulse 传 0</param>
    /// <param name="stepsPerSecond">每秒走过多少格色带，建议 8~20</param>
    public Vector3 SampleAt(double seconds, float speed, int charOffset, float stepsPerSecond = 12f)
    {
        double pos = seconds * speed * stepsPerSecond + charOffset;
        return SampleAtPosition(pos);
    }

    /// <summary>
    /// 在色带的任意浮点位置连续取色（循环取模 + 相邻两格插值）。
    /// </summary>
    public Vector3 SampleAtPosition(double pos)
    {
        if (Length < 2) return Vector3.Zero;
        if (double.IsNaN(pos) || double.IsInfinity(pos)) pos = 0.0;

        double wrapped = pos % Length;
        if (wrapped < 0.0) wrapped += Length;
        if (wrapped >= Length) wrapped -= Length;

        int i0 = (int)wrapped;
        int i1 = (i0 + 1) % Length;
        float f = (float)(wrapped - i0);

        var c0 = new Vector3(Colours[i0, 0], Colours[i0, 1], Colours[i0, 2]) / 255f;
        var c1 = new Vector3(Colours[i1, 0], Colours[i1, 1], Colours[i1, 2]) / 255f;
        return Vector3.Lerp(c0, c1, f);
    }

    /// <summary>由若干「色节点」生成色带。节点按 Position(0~1) 排序，首尾自动闭合。</summary>
    public static Palette FromStops(IReadOnlyList<ColourStop> stops, int steps = DefaultSteps, string name = "Custom")
        => PaletteUtil.BuildFromStops(stops, steps, name);

    private static int Mod(int v, int m)
    {
        var r = v % m;
        return r < 0 ? r + m : r;
    }
}

/// <summary>色节点：位置 0~1 + 颜色。</summary>
public readonly record struct ColourStop(float Position, Vector3 Colour);
