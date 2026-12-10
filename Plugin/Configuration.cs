using System;
using Dalamud.Configuration;
using NameplateSync.Models;

namespace NameplateSync;

[Serializable]
public class Configuration : IPluginConfiguration
{
    /// <summary>
    /// 默认同步服务器。走国内服务器：workers.dev 在无代理的国内网络下不可达，
    /// 尝试过 Cloudflare Workers（见 server-worker/），但普通玩家连不上，已回滚。
    /// </summary>
    public const string DefaultServerUrl = "ws://111.230.152.180:5088/ws";

    /// <summary>
    /// 1.0.2.0 误设为默认的那个 Cloudflare Workers 地址。
    /// 升级到 1.0.2.1 时会把「正好等于它」的配置迁回 <see cref="DefaultServerUrl"/>。
    /// </summary>
    public const string WorkersServerUrl = "wss://nameplatesync.sepia-storm.workers.dev/ws";

    public int Version { get; set; } = 3;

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

        // v3：1.0.2.0 把默认值改成了 Cloudflare Workers。
        // workers.dev 在国内无代理网络下解析不了，普通玩家连不上，
        // 所以把「正好是这个地址」的配置迁回国内服务器。
        // 只迁一次：之后再手动改成别的地址不会被覆盖。
        if (Version < 3 &&
            string.Equals(ServerUrl, WorkersServerUrl, StringComparison.OrdinalIgnoreCase))
        {
            ServerUrl = DefaultServerUrl;
            changed = true;
        }

        if (Version < 3)
        {
            Version = 3;
            changed = true;
        }

        return changed;
    }
}
