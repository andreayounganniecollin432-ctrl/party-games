using Dalamud.Configuration;

namespace FriendScope;

/// <summary>插件配置。所有字段都用公开属性，方便 Newtonsoft 序列化与后续迁移。</summary>
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>窗口打开时是否自动向服务器请求刷新好友列表。</summary>
    public bool AutoRefresh { get; set; } = true;

    /// <summary>自动刷新间隔（秒）。太低会被服务器限流，最低 20 秒。</summary>
    public int RefreshIntervalSeconds { get; set; } = 60;

    /// <summary>窗口关掉后是否仍然定时刷新（会一直占用网络请求，默认关）。</summary>
    public bool RefreshWhenClosed { get; set; }

    /// <summary>好友换服时在聊天栏提醒。</summary>
    public bool NotifyWorldChange { get; set; } = true;

    /// <summary>好友上线时在聊天栏提醒。</summary>
    public bool NotifyOnline { get; set; }

    /// <summary>列表里是否显示离线好友。</summary>
    public bool ShowOffline { get; set; } = true;

    /// <summary>排序方式：0=按服务器 1=按在线 2=按名字 3=按最近变动。</summary>
    public int SortMode { get; set; }

    /// <summary>只看在线好友。</summary>
    public bool OnlyOnline { get; set; }

    /// <summary>登录后自动打开窗口。</summary>
    public bool OpenOnLogin { get; set; }

    /// <summary>每个好友最后已知的状态，用来在离线/未刷新时补全显示。</summary>
    public Dictionary<ulong, CachedFriend> LastKnown { get; set; } = new();
}

/// <summary>一个好友的最后已知快照。</summary>
public sealed class CachedFriend
{
    public string Name { get; set; } = string.Empty;

    public ushort WorldId { get; set; }

    public string WorldName { get; set; } = string.Empty;

    public string ZoneName { get; set; } = string.Empty;

    public bool WasOnline { get; set; }

    public DateTime LastSeenUtc { get; set; }
}
