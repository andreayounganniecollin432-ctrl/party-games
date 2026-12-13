namespace FriendScope.Models;

/// <summary>一次刷新得到的好友快照。</summary>
public sealed class FriendSnapshot
{
    public ulong ContentId { get; init; }

    public string Name { get; init; } = string.Empty;

    public string FcTag { get; init; } = string.Empty;

    public ushort HomeWorldId { get; init; }

    public ushort CurrentWorldId { get; init; }

    public ushort LocationId { get; init; }

    public byte JobId { get; init; }

    /// <summary>原始的 OnlineStatus 位标志。</summary>
    public ulong StatusFlags { get; init; }

    public bool WaitingApproval { get; init; }

    /// <summary>游戏自己标记的「在别的服务器」。</summary>
    public bool IsOtherServer { get; init; }

    public string HomeWorldName { get; init; } = string.Empty;

    public string CurrentWorldName { get; init; } = string.Empty;

    public string ZoneName { get; init; } = string.Empty;

    public string JobName { get; init; } = string.Empty;

    public bool Online { get; init; }

    public string StatusText { get; init; } = string.Empty;

    /// <summary>本次刷新中检测到的「换服前」服务器（只在换服后的短时间里有值）。</summary>
    public ushort? PreviousWorldId { get; init; }

    public string? PreviousWorldName { get; init; }

    public DateTime? WorldChangedUtc { get; init; }

    /// <summary>本次刷新中检测到的「改名前的名字」。</summary>
    public string? RenamedFrom { get; init; }

    /// <summary>当前服务器是否来自本地缓存（说明这次没拿到实时数据）。</summary>
    public bool WorldFromCache { get; init; }

    public DateTime? LastSeenUtc { get; init; }

    /// <summary>最近一次换服是否还在高亮时间内。</summary>
    public bool RecentlyChanged(DateTime nowUtc, double seconds = 180)
        => WorldChangedUtc is { } at && (nowUtc - at).TotalSeconds <= seconds;
}

/// <summary>一条换服记录。</summary>
public sealed record WorldChange(ulong ContentId, string Name, string FromWorld, string ToWorld, DateTime AtUtc);
