namespace NameplateSync.Effects;

/// <summary>
/// 粒子类型。0 表示不画粒子。
/// </summary>
public enum ParticleKind
{
    None = 0,

    /// <summary>四角星光（原来唯一的一种）</summary>
    Sparkle = 1,

    /// <summary>细碎光尘，缓慢漂浮</summary>
    Dust = 2,

    /// <summary>萤火虫：缓慢游走 + 呼吸闪烁</summary>
    Fireflies = 3,

    /// <summary>泡泡：上升 + 描边高光</summary>
    Bubbles = 4,

    /// <summary>樱花瓣：旋转下落 + 左右摆动</summary>
    Petals = 5,

    /// <summary>雪花：细碎下落</summary>
    Snow = 6,

    /// <summary>余烬：上升加速 + 渐暗</summary>
    Embers = 7,

    /// <summary>星环：绕名字椭圆轨道 + 拖尾</summary>
    Orbit = 8,

    /// <summary>光晕：名字周围呼吸圆环</summary>
    Aura = 9,
}
