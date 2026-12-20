using System;
using System.Numerics;
using NameplateSync.Effects;

namespace NameplateSync.Models;

public enum StickerPosition
{
    Left = 0,
    Right = 1,
    Both = 2,
}

public class NameplateProfile
{
    /// <summary>
    /// 唯一玩家键，格式：角色名@服务器名
    /// </summary>
    public string PlayerKey { get; set; } = string.Empty;

    /// <summary>
    /// 是否启用个性化
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 自定义显示名称（留空则沿用原角色名）
    /// </summary>
    public string CustomName { get; set; } = string.Empty;

    /// <summary>
    /// 是否启用渐变色（关闭则使用 StartColor 纯色）
    /// </summary>
    public bool UseGradient { get; set; } = true;

    /// <summary>
    /// 流光模式：0=静态，1=双色往返流光，2=炫彩彩虹流光
    /// </summary>
    public int FlowMode { get; set; } = 0;

    /// <summary>
    /// 流光滚动速度
    /// </summary>
    public float FlowSpeed { get; set; } = 1.0f;

    /// <summary>
    /// 是否启用华丽光晕与星光粒子特效
    /// </summary>
    public bool EnableFancyFx { get; set; } = true;

    /// <summary>
    /// 特效粒子数量（4 ~ 24）
    /// </summary>
    public int SparkleCount { get; set; } = 12;

    /// <summary>
    /// 整体水平偏移（左右移动，适配不同长度的 ID / 部队简称）
    /// </summary>
    public float OverlayOffsetX { get; set; } = 0f;

    /// <summary>
    /// 贴纸与粒子分布半宽（适配不同长度的 ID）
    /// </summary>
    public float OverlayHalfWidth { get; set; } = 48f;

    /// <summary>
    /// 起始颜色 / 纯色 (Hex, 如 #FF9EBB)
    /// </summary>
    public string StartColorHex { get; set; } = "#FF9EBB";

    /// <summary>
    /// 渐变结束颜色 (Hex, 如 #9ED8FF)
    /// </summary>
    public string EndColorHex { get; set; } = "#9ED8FF";

    /// <summary>
    /// 描边/发光颜色 (Hex, 如 #3A1C2E)
    /// </summary>
    public string GlowColorHex { get; set; } = "#3A1C2E";

    /// <summary>
    /// 是否启用贴纸
    /// </summary>
    public bool EnableSticker { get; set; } = true;

    /// <summary>
    /// 内置贴纸 ID（例如 "cat_paw", "star", "heart", "crown"，或 "custom"）
    /// </summary>
    public string StickerId { get; set; } = "cat_paw";

    /// <summary>
    /// 自定义 PNG 贴纸的 Base64 数据（仅当 StickerId == "custom" 时有效，建议 <= 32KB）
    /// </summary>
    public string? CustomStickerBase64 { get; set; }

    /// <summary>
    /// 贴纸相对名牌的位置
    /// </summary>
    public StickerPosition StickerPos { get; set; } = StickerPosition.Left;

    /// <summary>
    /// 贴纸显示尺寸（像素）
    /// </summary>
    public float StickerSize { get; set; } = 24f;

    /// <summary>
    /// 贴纸垂直偏移（像素，微调对齐名牌高度）
    /// </summary>
    public float StickerOffsetY { get; set; } = 0f;

    /// <summary>
    /// 贴纸水平偏移（像素）
    /// </summary>
    public float StickerOffsetX { get; set; } = 6f;

    /// <summary>
    /// 特效（TextEffect 枚举值）。-1 表示使用旧字段推导。
    /// </summary>
    public int EffectId { get; set; } = -1;

    /// <summary>
    /// 预设色带 id（PalettePresets）。null/空 表示用自定义色带或旧字段。
    /// </summary>
    public string? PaletteId { get; set; }

    /// <summary>
    /// 自定义色节点（最多 8 个），格式 "#RRGGBB@percent"。为空则不用。
    /// </summary>
    public string[]? CustomPaletteHexes { get; set; }

    /// <summary>
    /// 粒子类型（ParticleKind 枚举值）。
    /// </summary>
    public int ParticleKindId { get; set; } = 0;

    /// <summary>
    /// 粒子大小倍率 0.5 ~ 2.0
    /// </summary>
    public float ParticleScale { get; set; } = 1.0f;

    /// <summary>
    /// 粒子颜色是否跟随色带（false = 用 StartColorHex 单色）
    /// </summary>
    public bool ParticleFollowPalette { get; set; } = true;

    /// <summary>
    /// 描边发光强度 0 ~ 1（映射到 SeStringDrawParams.EdgeStrength 只影响预览；实际名牌靠 EdgeColor 亮度实现）
    /// </summary>
    public float EdgeStrength { get; set; } = 0.6f;

    /// <summary>
    /// 主色模式：0 = 跟随特效炫彩（现状）；1 = 固定颜色
    /// </summary>
    public int FillMode { get; set; } = 0;

    /// <summary>
    /// FillMode = 1 时使用的主色 (Hex, 如 #FFFFFF)
    /// </summary>
    public string FillColorHex { get; set; } = "#FFFFFF";

    /// <summary>
    /// 是否启用描边（默认 true；关闭时渲染层将描边色设为与主色一致，视觉上隐藏描边）
    /// </summary>
    public bool EdgeEnabled { get; set; } = true;

    /// <summary>
    /// 描边模式：0 = 跟随主色（现状，edge = fg * intensity）；
    ///          1 = 固定颜色；2 = 独立炫彩（描边自己按特效流动，速度可不同）
    /// </summary>
    public int EdgeMode { get; set; } = 0;

    /// <summary>
    /// EdgeMode = 1 时使用的描边色 (Hex, 如 #3A1C2E)
    /// </summary>
    public string EdgeColorHex { get; set; } = "#3A1C2E";

    /// <summary>
    /// 描边强度倍率 0.2 ~ 1.5（EdgeMode = 0 时作为 fg 的乘数；EdgeMode = 1/2 时作为亮度缩放）
    /// </summary>
    public float EdgeIntensity { get; set; } = 0.45f;

    /// <summary>
    /// 是否启用自定义铭牌（开启后随 Profile 同步给其他玩家）
    /// </summary>
    public bool PlateEnabled { get; set; } = false;

    /// <summary>
    /// 自定义铭牌贴图主题 ID（"cat-white" / "purple"）
    /// </summary>
    public string PlateThemeId { get; set; } = "cat-white";

    /// <summary>
    /// 自定义铭牌底板样式：0 = 美术贴图，1 = 程序化渐变，2 = 矢量绘制
    /// </summary>
    public int PlateStyle { get; set; } = 0;

    /// <summary>
    /// 矢量绘制模式下的样式 ID（capsule / cat-ear / heart / star / cloud / bubble / bow / paw / petal / diamond）
    /// </summary>
    public string PlateVectorStyleId { get; set; } = "capsule";

    /// <summary>
    /// 自定义铭牌底板不透明度（0.2 ~ 1.0）
    /// </summary>
    public float PlateOpacity { get; set; } = 1.0f;

    /// <summary>
    /// 自定义铭牌缩放倍率（0.6 ~ 1.6）
    /// </summary>
    public float PlateScale { get; set; } = 1.0f;

    /// <summary>
    /// 自定义铭牌水平偏移（像素）
    /// </summary>
    public float PlateOffsetX { get; set; } = 0f;

    /// <summary>
    /// 自定义铭牌垂直偏移（像素）
    /// </summary>
    public float PlateOffsetY { get; set; } = 0f;

    /// <summary>
    /// 自定义铭牌外发光/边缘火焰颜色（Hex）
    /// </summary>
    public string PlateGlowHex { get; set; } = "#FF6AF0";

    /// <summary>
    /// 程序化铭牌底板渐变起点色（Hex）
    /// </summary>
    public string PlateStartHex { get; set; } = "#D63BFF";

    /// <summary>
    /// 程序化铭牌底板渐变终点色（Hex）
    /// </summary>
    public string PlateEndHex { get; set; } = "#7B2CBF";

    /// <summary>
    /// <summary>
    /// 自定义铭牌字体 ID（builtin-oswald-italic / builtin-orbitron / builtin-rajdhani / system-arial-italic / user:&lt;文件名&gt;）
    /// </summary>
    public string PlateFontId { get; set; } = "builtin-oswald-italic";

    /// <summary>
    /// 自定义铭牌字号倍率（0.7 ~ 1.6，乘在现有 fontSize 上）
    /// </summary>
    public float PlateFontScale { get; set; } = 1.0f;

    /// <summary>
    /// 自定义铭牌字间距（-2 ~ +8 px）
    /// </summary>
    public float PlateLetterSpacing { get; set; } = 0f;

    /// <summary>
    /// 自定义铭牌是否启用斜体（内置斜体字体本身即为斜体；对非斜体字体用微错位模拟）
    /// </summary>
    public bool PlateFontItalic { get; set; } = true;

    /// <summary>
    /// 自定义铭牌**文字**描边宽度（1 ~ 3 px，描边偏移量）。
    /// 注意和 PlateOutlineWidth（矢量底板外描边粗细）不是一回事。
    /// </summary>
    public int PlateTextOutlineWidth { get; set; } = 1;

    /// <summary>
    /// 矢量铭牌圆角半径占高度一半的比例（0 ~ 1，1 = 完全胶囊）
    /// </summary>
    public float PlateCornerRadius { get; set; } = 1.0f;

    /// <summary>
    /// 矢量铭牌**底板**外描边粗细（1 ~ 6 px）
    /// </summary>
    public float PlateOutlineWidth { get; set; } = 2.0f;

    /// <summary>
    /// 矢量铭牌外描边内侧到内描边的间距（0 ~ 6 px）
    /// </summary>
    public float PlateOutlineGap { get; set; } = 2.0f;

    /// <summary>
    /// 矢量铭牌内描边粗细（0 ~ 4 px，0 = 不画）
    /// </summary>
    public float PlateInnerOutlineWidth { get; set; } = 1.0f;

    /// <summary>
    /// 矢量铭牌主体填充色（Hex）
    /// </summary>
    public string PlateFillHex { get; set; } = "#FFFFFF";

    /// <summary>
    /// 矢量铭牌外描边色（Hex，淡粉）
    /// </summary>
    public string PlateOutlineHex { get; set; } = "#FFB6D5";

    /// <summary>
    /// 矢量铭牌内描边色（Hex，深粉）
    /// </summary>
    public string PlateInnerOutlineHex { get; set; } = "#FF7FA8";

    /// <summary>
    /// 矢量铭牌是否绘制左右猫爪装饰
    /// </summary>
    public bool PlateShowPaws { get; set; } = true;

    /// <summary>
    /// 矢量铭牌猫爪大小倍率（0.5 ~ 2.0）
    /// </summary>
    public float PlatePawScale { get; set; } = 1.0f;

    /// <summary>
    /// 矢量铭牌猫爪颜色（Hex）
    /// </summary>
    public string PlatePawHex { get; set; } = "#FF8FB8";

    /// <summary>
    /// 更新时间戳（UTC 秒）
    /// </summary>
    public long UpdatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>
    /// 从 1.0.0.x 旧配置字段迁移到 v2 字段（幂等：EffectId &gt;= 0 时跳过）。
    /// </summary>
    public void Migrate()
    {
        if (EffectId >= 0) return;

        EffectId = FlowMode switch
        {
            2 => (int)TextEffect.Rainbow,
            1 => (int)TextEffect.GradientWave,
            _ => UseGradient ? (int)TextEffect.Gradient : (int)TextEffect.Static,
        };

        if (string.IsNullOrEmpty(PaletteId))
            PaletteId = FlowMode == 2 ? "pride" : null;

        // 1.0.0.9 (3fb98f2) 已将 EnableFancyFx 与 FlowMode 解耦，迁移时直接按 EnableFancyFx 映射为 Sparkle (1)
        ParticleKindId = EnableFancyFx ? 1 : 0;
    }

    /// <summary>
    /// P1 过渡辅助：旧配置 UI 修改了 FlowMode / UseGradient / EnableFancyFx 时同步刷新 v2 字段。
    /// </summary>
    public void SyncFromLegacy()
    {
        EffectId = FlowMode switch
        {
            2 => (int)TextEffect.Rainbow,
            1 => (int)TextEffect.GradientWave,
            _ => UseGradient ? (int)TextEffect.Gradient : (int)TextEffect.Static,
        };
        PaletteId = FlowMode == 2 ? "pride" : null;
        ParticleKindId = EnableFancyFx ? 1 : 0;
    }
}
