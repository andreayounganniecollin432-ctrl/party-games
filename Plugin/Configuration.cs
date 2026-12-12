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

    public int Version { get; set; } = 4;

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
    /// 本地玩家自己的个性化配置
    /// </summary>
    public NameplateProfile MyProfile { get; set; } = new();

    /// <summary>
    /// 是否启用自定义铭牌（仅作用于本地玩家自己，不同步、不影响其他玩家）
    /// </summary>
    public bool EnableCustomPlate { get; set; } = false;

    /// <summary>
    /// 自定义铭牌水平微调偏移（像素）
    /// </summary>
    public float PlateOffsetX { get; set; } = 0f;

    /// <summary>
    /// 自定义铭牌垂直微调偏移（像素）
    /// </summary>
    public float PlateOffsetY { get; set; } = 0f;

    /// <summary>
    /// 自定义铭牌缩放倍率（0.6 ~ 1.6）
    /// </summary>
    public float PlateScale { get; set; } = 1.0f;

    /// <summary>
    /// 自定义铭牌底板渐变起点色（Hex）
    /// </summary>
    public string PlateStartHex { get; set; } = "#D63BFF";

    /// <summary>
    /// 自定义铭牌底板渐变终点色（Hex）
    /// </summary>
    public string PlateEndHex { get; set; } = "#7B2CBF";

    /// <summary>
    /// 自定义铭牌外发光颜色（Hex）
    /// </summary>
    public string PlateGlowHex { get; set; } = "#FF6AF0";

    /// <summary>
    /// 底板样式：0 = 美术贴图（固定配色，好看但起止色无效）；
    ///           1 = 程序化渐变（可用「起始色 / 结束色」调色，但没有金属材质）。
    /// </summary>
    public int PlateStyle { get; set; } = 0;

    /// <summary>
    /// 底板不透明度 0.2 ~ 1.0。
    /// 铭牌画在游戏 UI 之上，实心底板会盖住血条/小队/目标框；
    /// 调低这个值可以让底下的游戏 UI 透出来。
    /// </summary>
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

        if (Version < 4)
        {
            Version = 4;
            changed = true;
        }

        return changed;
    }
}
