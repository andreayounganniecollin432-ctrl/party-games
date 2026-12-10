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
    /// 本地玩家自己的个性化配置
    /// </summary>
    public NameplateProfile MyProfile { get; set; } = new();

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
