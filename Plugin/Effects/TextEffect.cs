namespace NameplateSync.Effects;

/// <summary>
/// 字体特效类型（与施工单 §6.4 一一对应）。
/// P1 实现 Static / Gradient / GradientWave / GradientPulse / Rainbow / Aurora 六种，
/// 其余枚举值（Neon / Fire / Ice / Fade）留待后续阶段实现并在 P1 降级为 GradientWave。
/// </summary>
public enum TextEffect
{
    Static = 0,          // 纯色（取色带第 0 格）
    Gradient = 1,        // 静态渐变：字符位置映射到色带
    GradientWave = 2,    // 波浪流光：时间 + 字符下标
    GradientPulse = 3,   // 呼吸脉冲：时间，整段同步
    Rainbow = 4,         // 彩虹循环：HSV 连续
    Aurora = 5,          // 极光：波浪 + 亮度调制
    Neon = 6,            // 霓虹：高饱和主色 + 亮描边
    Fire = 7,            // 火焰：向上流动 + 随机抖动
    Ice = 8,             // 冰晶：冷色 + 低频闪烁
    Fade = 9,            // 呼吸淡入淡出
}
