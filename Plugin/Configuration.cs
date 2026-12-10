using System;
using Dalamud.Configuration;
using NameplateSync.Models;

namespace NameplateSync;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>
    /// 同步服务器 WebSocket 地址（例如 ws://127.0.0.1:5088/ws 或 wss://your-domain.com/ws）
    /// </summary>
    public string ServerUrl { get; set; } = "ws://111.230.152.180:5088/ws";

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
}
