using System;
using Dalamud.Configuration;
using NameplateSync.Models;

namespace NameplateSync;

[Serializable]
public class Configuration : IPluginConfiguration
{
    /// <summary>
    /// Cloudflare Workers 同步服务器（WSS，自带 TLS）。
    /// 前提：*.workers.dev 需要代理才能从国内访问，未开代理的玩家连不上。
    /// </summary>
    public const string WorkersServerUrl = "wss://nameplatesync.sepia-storm.workers.dev/ws";

    /// <summary>
    /// 1.0.0.x ~ 1.0.2.1 期间的国内服务器地址（明文 ws://）。
    /// 1.0.2.2 起统一迁到 Workers。
    /// </summary>
    public const string LegacyServerUrl = "ws://111.230.152.180:5088/ws";

    /// <summary>当前默认：Workers。</summary>
    public const string DefaultServerUrl = WorkersServerUrl;

    public int Version { get; set; } = 5;

    /// <summary>
    /// 同步服务器 WebSocket 地址
    /// </summary>
    public string ServerUrl { get; set; } = DefaultServerUrl;

    /// <summary>
    /// 是否启用云端同步
    /// </summary>
    public bool EnableSync { get; set; } = true;

    /// <summary>
    /// 是否显示其他玩家的个性化 ID 与贴纸
    /// </summary>
    public bool ShowOthers { get; set; } = true;

    /// <summary>
    /// 隐藏所有玩家名牌上的部队简称（包含自己）
    /// </summary>
    public bool HideFreeCompanyTag { get; set; } = false;

    /// <summary>
    /// 启用 D3D11 额外渲染层（实验性）。
    /// 默认关闭：关闭时完全不 hook Present、不做状态备份，与旧版本行为一致。
    /// 开启后如果出现画面异常，一键关回即可。
    /// </summary>
    public bool EnableD3DLayer { get; set; } = false;

    /// <summary>
    /// 本地玩家自己的个性化配置
    /// </summary>
    public NameplateProfile MyProfile { get; set; } = new();

    /// <summary>
    /// 本地配置所属角色的稳定 ContentId，用于改名/转服后识别同一角色，不同步到云端（旧配置缺省为 0）。
    /// </summary>
    public ulong OwnerContentId { get; set; } = 0;

    /// <summary>
    /// [已废弃] 旧版仅本地生效的铭牌开关，已迁移至 MyProfile.PlateEnabled。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateEnabled，仅保留用于老配置升级迁移")]
    public bool EnableCustomPlate { get; set; } = false;

    /// <summary>
    /// [已废弃] 旧版自定义铭牌水平微调偏移，已迁移至 MyProfile.PlateOffsetX。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateOffsetX，仅保留用于老配置升级迁移")]
    public float PlateOffsetX { get; set; } = 0f;

    /// <summary>
    /// [已废弃] 旧版自定义铭牌垂直微调偏移，已迁移至 MyProfile.PlateOffsetY。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateOffsetY，仅保留用于老配置升级迁移")]
    public float PlateOffsetY { get; set; } = 0f;

    /// <summary>
    /// [已废弃] 旧版自定义铭牌缩放倍率，已迁移至 MyProfile.PlateScale。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateScale，仅保留用于老配置升级迁移")]
    public float PlateScale { get; set; } = 1.0f;

    /// <summary>
    /// [已废弃] 旧版自定义铭牌底板渐变起点色，已迁移至 MyProfile.PlateStartHex。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateStartHex，仅保留用于老配置升级迁移")]
    public string PlateStartHex { get; set; } = "#D63BFF";

    /// <summary>
    /// [已废弃] 旧版自定义铭牌底板渐变终点色，已迁移至 MyProfile.PlateEndHex。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateEndHex，仅保留用于老配置升级迁移")]
    public string PlateEndHex { get; set; } = "#7B2CBF";

    /// <summary>
    /// [已废弃] 旧版自定义铭牌外发光颜色，已迁移至 MyProfile.PlateGlowHex。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateGlowHex，仅保留用于老配置升级迁移")]
    public string PlateGlowHex { get; set; } = "#FF6AF0";

    /// <summary>
    /// [已废弃] 旧版底板样式，已迁移至 MyProfile.PlateStyle。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateStyle，仅保留用于老配置升级迁移")]
    public int PlateStyle { get; set; } = 0;

    /// <summary>
    /// [已废弃] 旧版底板不透明度，已迁移至 MyProfile.PlateOpacity。
    /// </summary>
    [Obsolete("已迁移至 MyProfile.PlateOpacity，仅保留用于老配置升级迁移")]
    public float PlateOpacity { get; set; } = 1.0f;

    /// <summary>
    /// 把老配置迁移到当前版本。返回 true 表示有改动，需要回写。
    /// </summary>
    public bool Migrate()
    {
        var changed = false;

        // v4：回到 Cloudflare Workers。
        // 1.0.2.1 短暂把默认值回滚成国内明文地址，这里把「正好是那个地址」的配置迁回 Workers。
        // 只迁一次：之后玩家手动改成别的地址不会被覆盖。
        if (Version < 4 &&
            string.Equals(ServerUrl, LegacyServerUrl, StringComparison.OrdinalIgnoreCase))
        {
            ServerUrl = WorkersServerUrl;
            changed = true;
        }

        // v5：将旧 Configuration 顶层的仅本地铭牌配置迁移进 MyProfile（随同步生效），仅迁一次。
        if (Version < 5)
        {
            MyProfile ??= new NameplateProfile();
            if (IsMyProfilePlateAtDefault(MyProfile))
            {
#pragma warning disable CS0618
                MyProfile.PlateEnabled = EnableCustomPlate;
                MyProfile.PlateStyle = PlateStyle == 1 ? 1 : 0;
                MyProfile.PlateOpacity = float.IsFinite(PlateOpacity) ? Math.Clamp(PlateOpacity, 0.2f, 1.0f) : 1.0f;
                MyProfile.PlateScale = float.IsFinite(PlateScale) ? Math.Clamp(PlateScale, 0.6f, 1.6f) : 1.0f;
                MyProfile.PlateOffsetX = float.IsFinite(PlateOffsetX) ? Math.Clamp(PlateOffsetX, -200f, 200f) : 0f;
                MyProfile.PlateOffsetY = float.IsFinite(PlateOffsetY) ? Math.Clamp(PlateOffsetY, -200f, 200f) : 0f;
                if (!string.IsNullOrWhiteSpace(PlateGlowHex))
                    MyProfile.PlateGlowHex = PlateGlowHex;
                if (!string.IsNullOrWhiteSpace(PlateStartHex))
                    MyProfile.PlateStartHex = PlateStartHex;
                if (!string.IsNullOrWhiteSpace(PlateEndHex))
                    MyProfile.PlateEndHex = PlateEndHex;
#pragma warning restore CS0618
            }

            if (string.IsNullOrWhiteSpace(MyProfile.PlateThemeId))
                MyProfile.PlateThemeId = "cat-white";

            Version = 5;
            changed = true;
        }

        return changed;
    }

    private static bool IsMyProfilePlateAtDefault(NameplateProfile p)
    {
        return !p.PlateEnabled
            && (string.IsNullOrWhiteSpace(p.PlateThemeId) || string.Equals(p.PlateThemeId, "cat-white", StringComparison.OrdinalIgnoreCase))
            && p.PlateStyle == 0
            && MathF.Abs(p.PlateOpacity - 1.0f) < 0.001f
            && MathF.Abs(p.PlateScale - 1.0f) < 0.001f
            && MathF.Abs(p.PlateOffsetX) < 0.001f
            && MathF.Abs(p.PlateOffsetY) < 0.001f
            && (string.IsNullOrWhiteSpace(p.PlateGlowHex) || string.Equals(p.PlateGlowHex, "#FF6AF0", StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(p.PlateStartHex) || string.Equals(p.PlateStartHex, "#D63BFF", StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(p.PlateEndHex) || string.Equals(p.PlateEndHex, "#7B2CBF", StringComparison.OrdinalIgnoreCase));
    }
}
