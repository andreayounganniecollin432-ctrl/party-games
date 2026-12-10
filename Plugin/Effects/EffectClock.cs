using System.Diagnostics;

namespace NameplateSync.Effects;

/// <summary>
/// 全局特效时钟。double 秒，永不失精度；每帧只采样一次，同帧内所有名牌共享同一相位。
/// </summary>
public static class EffectClock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();

    /// <summary>自插件加载起的毫秒数。</summary>
    public static long ElapsedMs { get; private set; }

    /// <summary>自插件加载起的秒数（double）。所有相位计算只用这个。</summary>
    public static double Seconds => ElapsedMs / 1000.0;

    /// <summary>在 Plugin.OnDraw() 开头调用，每帧一次。</summary>
    public static void Sample() => ElapsedMs = Watch.ElapsedMilliseconds;
}
