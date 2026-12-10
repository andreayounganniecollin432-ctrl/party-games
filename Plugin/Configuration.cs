using System;
using Dalamud.Configuration;
using NameplateSync.Models;

namespace NameplateSync;

[Serializable]
public class Configuration : IPluginConfiguration
{
    /// <summary>
    /// 当前默认同步服务器（Cloudflare Workers 版，HTTPS/WSS 自带 TLS）。
    /// </summary>
    public const string DefaultServerUrl = "wss://nameplatesync.sepia-storm.workers.dev/ws";

    /// <summary>
    /// 1.0.0.x 时期的默认地址（明文 ws://）。
    /// 老玩家本地配置里存的就是这个，升级后自动迁移到新地址，不用手动改。
    /// </summary>
    public const string LegacyServerUrl = "ws://111.230.152.180:5088/ws";

    public int Version { get; set; } = 2;

    /// <summary>
    /// 同步服务器 WebSocket 地址（例如 wss://your-domain.com/ws）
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
    /// 本地玩家自己的个性化配置
    /// </summary>
    public NameplateProfile MyProfile { get; set; } = new();

    /// <summary>
    /// 把老配置迁移到当前版本。返回 true 表示有改动，需要回写。
    /// </summary>
    public bool Migrate()
    {
        var changed = false;

        // 明文地址 -> WSS。只迁移「正好是旧默认值」的情况，
        // 玩家自己填过的地址不动。
        if (string.Equals(ServerUrl, LegacyServerUrl, StringComparison.OrdinalIgnoreCase))
        {
            ServerUrl = DefaultServerUrl;
            changed = true;
        }

        if (Version < 2)
        {
            Version = 2;
            changed = true;
        }

        return changed;
    }
}
