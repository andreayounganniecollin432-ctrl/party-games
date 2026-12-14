using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FriendScope.Models;

namespace FriendScope.Services;

/// <summary>
/// 负责读游戏内存里的好友列表（InfoProxyFriendList），并主动向服务器发刷新请求。
/// 游戏原生好友列表要手动点刷新才会更新「当前所在服务器」，这里就是替玩家按那个按钮。
/// </summary>
public sealed class FriendListService
{
    /// <summary>好友列表上限按 200 处理，超出说明内存数据异常。</summary>
    private const int MaxEntries = 200;

    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly GameDataResolver resolver;
    private readonly Action markDirty;

    private readonly Dictionary<ulong, FriendSnapshot> previous = new();
    private readonly Dictionary<ulong, WorldChange> changeHighlights = new();
    private readonly List<WorldChange> changes = new();

    private DateTime lastRequestAttemptUtc = DateTime.MinValue;
    private DateTime lastReadUtc = DateTime.MinValue;
    private DateTime? pendingReadUtc;
    private bool requestInFlight;

    public FriendListService(
        IClientState clientState,
        IObjectTable objectTable,
        IChatGui chatGui,
        IPluginLog log,
        Configuration config,
        GameDataResolver resolver,
        Action markDirty)
    {
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.chatGui = chatGui;
        this.log = log;
        this.config = config;
        this.resolver = resolver;
        this.markDirty = markDirty;
    }

    public IReadOnlyList<FriendSnapshot> Friends { get; private set; } = Array.Empty<FriendSnapshot>();

    public IReadOnlyList<WorldChange> RecentChanges => changes;

    public DateTime LastRefreshUtc { get; private set; }

    public DateTime LastRequestUtc { get; private set; }

    public bool HasRefreshed => LastRefreshUtc != default;

    /// <summary>最近一次读取时游戏内存里报告的好友条目数（可能是 0，表示还没加载到数据）。</summary>
    public uint LastEntryCount { get; private set; }

    public bool RequestInFlight => requestInFlight;

    public uint MyWorldId { get; private set; }

    public string MyWorldName { get; private set; } = string.Empty;

    public bool IsLoggedIn => clientState.IsLoggedIn;

    /// <summary>每帧调用：到点就发请求 / 读一次内存。</summary>
    public void Tick(bool windowOpen)
    {
        if (!clientState.IsLoggedIn)
        {
            if (Friends.Count > 0)
                ResetLists();
            return;
        }

        UpdateMyWorld();
        var now = DateTime.UtcNow;

        if (config.AutoRefresh && (windowOpen || config.RefreshWhenClosed))
        {
            var interval = Math.Clamp(config.RefreshIntervalSeconds, 20, 600);
            if ((now - lastRequestAttemptUtc).TotalSeconds >= interval)
                RequestRefresh(false);
        }

        var readDue = pendingReadUtc is { } at && now >= at;
        var windowReadDue = windowOpen && (now - lastReadUtc).TotalMilliseconds >= 900;

        if (readDue || windowReadDue)
            ReadNow();
    }

    /// <summary>请求服务器刷新好友列表。返回 false 表示游戏拒绝/还没登录。</summary>
    public bool RequestRefresh(bool manual)
    {
        if (!clientState.IsLoggedIn)
            return false;

        var now = DateTime.UtcNow;
        var minGapMs = manual ? 2000 : 5000;
        if ((now - lastRequestAttemptUtc).TotalMilliseconds < minGapMs)
            return false;

        lastRequestAttemptUtc = now;

        var ok = false;
        try
        {
            unsafe
            {
                var proxy = InfoProxyFriendList.Instance();
                if (proxy != null)
                    ok = proxy->RequestData();
            }
        }
        catch (Exception ex)
        {
            log.Warning(ex, "请求好友列表刷新失败");
        }

        if (ok)
        {
            requestInFlight = true;
            LastRequestUtc = now;
        }

        // 服务器回包大约 0.5~2 秒；不管游戏接没接受请求，都安排一次读取，
        // 因为即使 RequestData 返回 false，已有数据也可能刚被服务端推送更新。
        pendingReadUtc = now.AddSeconds(1.5);

        return ok;
    }

    /// <summary>窗口刚打开时调用：立刻请求一次，让数据尽快变新。</summary>
    public void OnWindowOpened()
    {
        if (!clientState.IsLoggedIn)
            return;

        RequestRefresh(true);
        ReadNow();
    }

    /// <summary>读一次游戏内存中的好友列表。</summary>
    public unsafe void ReadNow()
    {
        if (!clientState.IsLoggedIn)
            return;

        var proxy = InfoProxyFriendList.Instance();
        if (proxy == null || proxy->CharData == null)
            return;

        var count = proxy->EntryCount;
        if (count > MaxEntries)
        {
            log.Warning("好友列表条目数异常（{Count}），跳过本次读取", count);
            return;
        }

        var now = DateTime.UtcNow;
        var span = proxy->CharDataSpan;
        var list = new List<FriendSnapshot>((int)Math.Min(count, (uint)MaxEntries));
        var cacheChanged = false;
        LastEntryCount = count;

        foreach (ref readonly var data in span)
        {
            if (data.ContentId == 0)
                continue;

            var name = data.NameString;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var flags = (ulong)data.State;
            var online = IsOnline(flags);
            var contentId = data.ContentId;

            config.LastKnown.TryGetValue(contentId, out var cache);

            var currentWorldId = data.CurrentWorld;
            var worldFromCache = false;
            if (currentWorldId == 0 && cache is { WorldId: > 0 })
            {
                currentWorldId = cache.WorldId;
                worldFromCache = true;
            }

            var currentWorldName = worldFromCache ? cache!.WorldName : resolver.ResolveWorld(currentWorldId);
            if (string.IsNullOrEmpty(currentWorldName) && cache is not null && !string.IsNullOrEmpty(cache.WorldName))
                currentWorldName = cache.WorldName;

            var zoneName = resolver.ResolveZone(data.Location);
            if (string.IsNullOrEmpty(zoneName) && !online && cache is not null)
                zoneName = cache.ZoneName;

            var jobName = resolver.ResolveJob(data.Job);

            // 同一个 ContentId 换了名字 = 好友改名。备注按 ContentId 存，所以备注不会丢。
            string? renamedFrom = null;
            if (cache is not null
                && !string.IsNullOrEmpty(cache.Name)
                && !string.Equals(cache.Name, name, StringComparison.Ordinal))
            {
                renamedFrom = cache.Name;

                if (config.NotifyRename)
                {
                    var note = config.FriendNotes.TryGetValue(contentId, out var savedNote)
                               && !string.IsNullOrEmpty(savedNote.Note)
                        ? savedNote.Note
                        : null;

                    chatGui.Print(
                        note is null
                            ? $"好友「{cache.Name}」改名为「{name}」"
                            : $"你备注为「{note}」的好友改名为「{name}」（原来叫「{cache.Name}」）",
                        "好友雷达");
                }
            }

            ushort? previousWorldId = null;
            string? previousWorldName = null;
            DateTime? changedUtc = null;

            var changedThisRead = false;
            if (previous.TryGetValue(contentId, out var prev)
                && prev.Online
                && online
                && prev.CurrentWorldId != 0
                && currentWorldId != 0
                && prev.CurrentWorldId != currentWorldId)
            {
                previousWorldId = prev.CurrentWorldId;
                previousWorldName = prev.CurrentWorldName;
                changedUtc = now;
                changedThisRead = true;

                var change = new WorldChange(contentId, name, prev.CurrentWorldName, currentWorldName, now);
                changes.Insert(0, change);
                if (changes.Count > 50)
                    changes.RemoveAt(changes.Count - 1);
                changeHighlights[contentId] = change;

                if (config.NotifyWorldChange && ShouldNotifyForFriend(contentId))
                    chatGui.Print($"好友 {DisplayName(contentId, name)} 从「{prev.CurrentWorldName}」换到了「{currentWorldName}」", "好友雷达");
            }

            // 换服高亮保留 3 分钟，这样「旧服 → 新服」和 NEW 标记不会只闪一秒。
            if (!changedThisRead && online && changeHighlights.TryGetValue(contentId, out var highlight))
            {
                if ((now - highlight.AtUtc).TotalSeconds <= 180)
                {
                    previousWorldName = highlight.FromWorld;
                    changedUtc = highlight.AtUtc;
                }
                else
                {
                    changeHighlights.Remove(contentId);
                }
            }

            if (!online)
                changeHighlights.Remove(contentId);

            if (previous.TryGetValue(contentId, out var prevOnline)
                && !prevOnline.Online
                && online
                && config.NotifyOnline
                && ShouldNotifyForFriend(contentId))
                chatGui.Print($"好友 {DisplayName(contentId, name)} 上线了（{currentWorldName}）", "好友雷达");

            var entry = new FriendSnapshot
            {
                ContentId = contentId,
                Name = name,
                FcTag = data.FCTagString,
                HomeWorldId = data.HomeWorld,
                CurrentWorldId = currentWorldId,
                LocationId = data.Location,
                JobId = data.Job,
                StatusFlags = flags,
                WaitingApproval = data.WaitingForFriendListApproval,
                IsOtherServer = data.IsOtherServer,
                HomeWorldName = resolver.ResolveWorld(data.HomeWorld),
                CurrentWorldName = currentWorldName,
                ZoneName = zoneName,
                JobName = jobName,
                Online = online,
                StatusText = BuildStatusText(flags, online),
                PreviousWorldId = previousWorldId,
                PreviousWorldName = previousWorldName,
                WorldChangedUtc = changedUtc,
                WorldFromCache = worldFromCache,
                LastSeenUtc = cache?.LastSeenUtc,
                RenamedFrom = renamedFrom,
            };

            list.Add(entry);

            var cacheWorldId = entry.CurrentWorldId != 0 ? entry.CurrentWorldId : cache?.WorldId ?? 0;
            var cacheWorldName = !string.IsNullOrEmpty(entry.CurrentWorldName) ? entry.CurrentWorldName : cache?.WorldName ?? string.Empty;
            var cacheZoneName = !string.IsNullOrEmpty(entry.ZoneName) ? entry.ZoneName : cache?.ZoneName ?? string.Empty;

            if (cache is null
                || cache.WorldId != cacheWorldId
                || cache.WorldName != cacheWorldName
                || cache.ZoneName != cacheZoneName
                || cache.WasOnline != online)
            {
                cacheChanged = true;
            }

            config.LastKnown[contentId] = new CachedFriend
            {
                Name = name,
                WorldId = cacheWorldId,
                WorldName = cacheWorldName,
                ZoneName = cacheZoneName,
                WasOnline = online,
                LastSeenUtc = online ? now : cache?.LastSeenUtc ?? now,
            };
        }

        Friends = list;
        previous.Clear();
        foreach (var friend in list)
            previous[friend.ContentId] = friend;

        LastRefreshUtc = now;
        lastReadUtc = now;
        if (pendingReadUtc is { } pendingAt && now >= pendingAt)
            pendingReadUtc = null;
        requestInFlight = false;

        // 好友数量上限 200，缓存比这个多说明是旧数据，顺手裁掉
        if (config.LastKnown.Count > 400)
        {
            foreach (var key in config.LastKnown.Keys.Take(config.LastKnown.Count - 400).ToList())
                config.LastKnown.Remove(key);
        }

        if (cacheChanged)
            markDirty();
    }

    public void ResetLists()
    {
        Friends = Array.Empty<FriendSnapshot>();
        previous.Clear();
        changeHighlights.Clear();
        changes.Clear();
        requestInFlight = false;
        pendingReadUtc = null;
        LastRefreshUtc = default;
        LastEntryCount = 0;
    }

    private void UpdateMyWorld()
    {
        var player = objectTable.LocalPlayer;
        if (player == null)
        {
            MyWorldId = 0;
            MyWorldName = string.Empty;
            return;
        }

        MyWorldId = player.CurrentWorld.RowId;
        MyWorldName = resolver.ResolveWorld((ushort)MyWorldId);
    }

    /// <summary>有备注就优先用备注，聊天提醒里更好认。</summary>
    private string DisplayName(ulong contentId, string fallback)
        => config.FriendNotes.TryGetValue(contentId, out var note) && !string.IsNullOrEmpty(note.Note)
            ? note.Note
            : fallback;

    /// <summary>判断换服/上线聊天提醒是否应对该好友发送（开启「只提醒关注」时仅关注好友通过）。</summary>
    private bool ShouldNotifyForFriend(ulong contentId)
        => !config.NotifyFollowedOnly || (config.FollowedFriends?.Contains(contentId) ?? false);

    /// <summary>只要不是「纯离线位」就算在线。Offline 本身是 0，所以不能直接判断 == Online。</summary>
    private static bool IsOnline(ulong flags)
    {
        const ulong offlineBits = (ulong)(
            InfoProxyCommonList.CharacterData.OnlineStatus.Disconnected
            | InfoProxyCommonList.CharacterData.OnlineStatus.WaitingForFriendListApproval
            | InfoProxyCommonList.CharacterData.OnlineStatus.OfflineExd
            | InfoProxyCommonList.CharacterData.OnlineStatus.NotFound);

        return (flags & ~offlineBits) != 0;
    }

    private static string BuildStatusText(ulong flags, bool online)
    {
        var status = (InfoProxyCommonList.CharacterData.OnlineStatus)flags;

        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.WaitingForFriendListApproval) != 0)
            return "待通过好友申请";
        if (!online)
            return "离线";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.AwayFromKeyboard) != 0)
            return "暂离";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.Busy) != 0)
            return "忙碌";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.PvP) != 0)
            return "PvP 中";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.WaitingForDutyFinder) != 0)
            return "排本中";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.LookingForParty) != 0)
            return "找队伍";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.ViewingCutscene) != 0)
            return "过场动画";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.RolePlaying) != 0)
            return "RP 中";
        if ((status & InfoProxyCommonList.CharacterData.OnlineStatus.AnotherWorld) != 0)
            return "跨服中";

        return "在线";
    }
}
