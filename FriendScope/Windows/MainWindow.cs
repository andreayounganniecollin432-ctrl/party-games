using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FriendScope.Models;
using FriendScope.Services;

namespace FriendScope.Windows;

/// <summary>好友雷达主窗口：好友当前服务器一览。</summary>
public sealed class MainWindow : Window
{
    private static readonly Vector4 HeaderColor = new(1.00f, 0.84f, 0.42f, 1.00f);
    private static readonly Vector4 TextColor = new(0.92f, 0.92f, 0.92f, 1.00f);
    private static readonly Vector4 DimColor = new(0.60f, 0.60f, 0.62f, 1.00f);
    private static readonly Vector4 SameWorldColor = new(0.44f, 0.92f, 0.58f, 1.00f);
    private static readonly Vector4 OtherWorldColor = new(1.00f, 0.72f, 0.35f, 1.00f);
    private static readonly Vector4 ChangedColor = new(1.00f, 0.46f, 0.74f, 1.00f);
    private static readonly Vector4 OfflineColor = new(0.55f, 0.55f, 0.58f, 1.00f);

    private readonly Configuration config;
    private readonly FriendListService service;
    private readonly Action saveConfig;
    private readonly Action showFloatButton;

    private string search = string.Empty;

    private string noteBuffer = string.Empty;
    private bool focusNoteInput;
    private ulong? noteEditingId;

    public MainWindow(Configuration config, FriendListService service, Action saveConfig, Action showFloatButton)
        : base("好友雷达###FriendScopeMain")
    {
        this.config = config;
        this.service = service;
        this.saveConfig = saveConfig;
        this.showFloatButton = showFloatButton;

        Size = new Vector2(860, 560);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(680, 420),
            MaximumSize = new Vector2(1600, 1200),
        };
    }

    public override void Draw()
    {
        DrawHeader();
        DrawToolbar();
        DrawNoteEditorBar();
        ImGui.Separator();
        DrawWorldSummary();
        DrawTable();
        DrawFooter();
    }

    private void DrawHeader()
    {
        var friends = service.Friends;
        var online = friends.Count(f => f.Online);
        var crossWorld = friends.Count(f => f.Online && f.CurrentWorldId != 0 && f.CurrentWorldId != service.MyWorldId);
        var sameWorld = friends.Count(f => f.Online && f.CurrentWorldId != 0 && f.CurrentWorldId == service.MyWorldId);

        ImGui.TextColored(HeaderColor, "好友雷达");
        ImGui.SameLine();
        ImGui.TextDisabled(
            $"好友 {friends.Count} · 在线 {online} · 同服 {sameWorld} · 跨服 {crossWorld}");

        ImGui.SameLine();
        if (string.IsNullOrEmpty(service.MyWorldName))
            ImGui.TextDisabled("你在【未知】");
        else
            ImGui.TextDisabled($"你在【{service.MyWorldName}】");

        ImGui.SameLine();
        if (ImGui.Button(service.RequestInFlight ? "刷新中…" : "立即刷新", new Vector2(96, 0)))
        {
            service.RequestRefresh(true);
            service.ReadNow();
        }

        ImGui.SameLine();
        if (ImGui.Button($"变动 {service.RecentChanges.Count}", new Vector2(80, 0)))
            ImGui.OpenPopup("##friendscope-changes");

        DrawChangesPopup();
    }

    private void DrawChangesPopup()
    {
        if (!ImGui.BeginPopup("##friendscope-changes"))
            return;

        ImGui.TextColored(HeaderColor, "最近的换服记录（本次登录起）");
        ImGui.Separator();
        if (service.RecentChanges.Count == 0)
        {
            ImGui.TextDisabled("还没有好友换服。");
        }
        else
        {
            var now = DateTime.UtcNow;
            foreach (var change in service.RecentChanges)
            {
                var ago = FormatAgo(now - change.AtUtc);
                ImGui.TextUnformatted($"{ago}  {change.Name}");
                ImGui.SameLine();
                ImGui.TextDisabled($"{change.FromWorld} → {change.ToWorld}");
            }
        }

        ImGui.EndPopup();
    }

    private void DrawToolbar()
    {
        // 第一行：自动刷新控制
        var autoRefresh = config.AutoRefresh;
        if (ImGui.Checkbox("自动刷新", ref autoRefresh))
        {
            config.AutoRefresh = autoRefresh;
            saveConfig();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("窗口打开时按间隔自动向服务器请求好友列表，效果等于替你点游戏里的刷新按钮。");

        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        var interval = config.RefreshIntervalSeconds;
        if (ImGui.SliderInt("##interval", ref interval, 20, 300, "每 %d 秒"))
        {
            config.RefreshIntervalSeconds = Math.Clamp(interval, 20, 300);
            saveConfig();
        }

        ImGui.SameLine();
        var whenClosed = config.RefreshWhenClosed;
        if (ImGui.Checkbox("关窗口也刷新", ref whenClosed))
        {
            config.RefreshWhenClosed = whenClosed;
            saveConfig();
        }

        // 第二行：聊天栏提醒开关
        var notifyWorld = config.NotifyWorldChange;
        if (ImGui.Checkbox("换服提醒", ref notifyWorld))
        {
            config.NotifyWorldChange = notifyWorld;
            saveConfig();
        }

        ImGui.SameLine();
        var notifyOnline = config.NotifyOnline;
        if (ImGui.Checkbox("上线提醒", ref notifyOnline))
        {
            config.NotifyOnline = notifyOnline;
            saveConfig();
        }

        ImGui.SameLine();
        var notifyFollowedOnly = config.NotifyFollowedOnly;
        if (ImGui.Checkbox("只提醒关注", ref notifyFollowedOnly))
        {
            config.NotifyFollowedOnly = notifyFollowedOnly;
            saveConfig();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("勾选后，换服提醒与上线提醒只对星标关注的好友发送聊天通知（改名提醒不受影响）。");

        ImGui.SameLine();
        var notifyRename = config.NotifyRename;
        if (ImGui.Checkbox("改名提醒", ref notifyRename))
        {
            config.NotifyRename = notifyRename;
            saveConfig();
        }

        // 第三行：筛选、排序与搜索
        var onlyFollowed = config.OnlyFollowed;
        if (ImGui.Checkbox("只看关注", ref onlyFollowed))
        {
            config.OnlyFollowed = onlyFollowed;
            saveConfig();
        }

        ImGui.SameLine();
        var onlyOnline = config.OnlyOnline;
        if (ImGui.Checkbox("只看在线", ref onlyOnline))
        {
            config.OnlyOnline = onlyOnline;
            saveConfig();
        }

        ImGui.SameLine();
        var showOffline = config.ShowOffline;
        if (ImGui.Checkbox("显示离线", ref showOffline))
        {
            config.ShowOffline = showOffline;
            saveConfig();
        }

        ImGui.SameLine();
        var sortMode = config.SortMode;
        ImGui.SetNextItemWidth(120);
        if (ImGui.Combo("##sort", ref sortMode, new[] { "按服务器", "按在线", "按名字", "按最近变动" }, 4))
        {
            config.SortMode = Math.Clamp(sortMode, 0, 3);
            saveConfig();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##search", "搜索名字 / 服务器 / 区域 / 部队", ref search, 64);

        // 第四行：关闭主窗口后的圆形按钮
        var showButton = config.ShowFloatButton;
        if (ImGui.Checkbox("关闭主窗口后显示圆形按钮", ref showButton))
        {
            config.ShowFloatButton = showButton;
            saveConfig();
        }

        ImGui.SameLine();
        ImGui.TextDisabled("点按钮即可重新展开这个界面；按钮可拖动，右键可隐藏。");

        ImGui.SameLine();
        if (ImGui.Button("现在显示按钮"))
            showFloatButton();
    }

    /// <summary>主窗口打开并定位到某个好友。</summary>
    public void FocusFriend(string name)
    {
        search = name;
    }

    private void DrawWorldSummary()
    {
        var groups = service.Friends
            .Where(f => f.Online && f.CurrentWorldId != 0)
            .GroupBy(f => f.CurrentWorldName)
            .Where(g => !string.IsNullOrEmpty(g.Key))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(10)
            .ToArray();

        if (groups.Length == 0)
            return;

        ImGui.TextDisabled("在线好友分布：");
        ImGui.SameLine();
        for (var i = 0; i < groups.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine();

            var isMyWorld = groups[i].Key == service.MyWorldName;
            ImGui.TextColored(isMyWorld ? SameWorldColor : OtherWorldColor, $"{groups[i].Key} ×{groups[i].Count()}");
        }
    }

    private void DrawTable()
    {
        var now = DateTime.UtcNow;
        var visible = service.Friends
            .Where(MatchesSearch)
            .Where(f => !config.OnlyFollowed || IsFollowed(f.ContentId))
            .Where(f => !config.OnlyOnline || f.Online)
            .Where(f => config.ShowOffline || f.Online)
            .ToList();

        SortFriends(visible);

        const ImGuiTableFlags tableFlags =
            ImGuiTableFlags.RowBg
            | ImGuiTableFlags.BordersInnerV
            | ImGuiTableFlags.BordersOuter
            | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.SizingStretchProp
            | ImGuiTableFlags.PadOuterX;

        var footerHeight = ImGui.GetTextLineHeightWithSpacing() * 2.0f + 12f;
        var tableHeight = MathF.Max(140f, ImGui.GetContentRegionAvail().Y - footerHeight);

        if (visible.Count == 0)
        {
            if (!service.HasRefreshed)
                ImGui.TextDisabled("正在等待游戏返回好友列表…");
            else if (service.LastEntryCount == 0)
                ImGui.TextDisabled("游戏还没返回任何好友数据。如果好友列表明明是空的、或者一直不出现，请先在游戏里按 O 打开一次好友列表，再回到这里。");
            else
                ImGui.TextDisabled("没有符合条件的好友。");

            return;
        }

        if (!ImGui.BeginTable("##friendscope-table", 5, tableFlags, new Vector2(0, tableHeight)))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("好友", ImGuiTableColumnFlags.WidthStretch, 2.4f);
        ImGui.TableSetupColumn("当前服务器", ImGuiTableColumnFlags.WidthStretch, 1.8f);
        ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 86f);
        ImGui.TableSetupColumn("区域", ImGuiTableColumnFlags.WidthStretch, 1.7f);
        ImGui.TableSetupColumn("职业", ImGuiTableColumnFlags.WidthFixed, 56f);
        ImGui.TableHeadersRow();

        foreach (var friend in visible)
            DrawRow(friend, now);

        ImGui.EndTable();
    }

    private void DrawRow(FriendSnapshot friend, DateTime nowUtc)
    {
        ImGui.TableNextRow();

        // 星标关注 + 名字 + 部队简称
        ImGui.TableNextColumn();
        var followed = IsFollowed(friend.ContentId);
        ImGui.PushID($"star-{friend.ContentId}");
        ImGui.PushStyleColor(ImGuiCol.Text, followed ? HeaderColor : DimColor);
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.12f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.22f));
        if (ImGui.SmallButton(followed ? "★" : "☆"))
            ToggleFollow(friend.ContentId);
        ImGui.PopStyleColor(4);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(followed ? "已关注（点击取消关注）" : "点击关注好友（换服/上线提醒与「只看关注」生效）");
        ImGui.PopID();

        ImGui.SameLine(0f, 4f);
        var nameColor = friend.Online ? TextColor : OfflineColor;
        var note = GetNote(friend.ContentId);
        var noteText = note?.Note;
        var hasNote = !string.IsNullOrEmpty(noteText);

        ImGui.TextColored(nameColor, hasNote ? noteText! : friend.Name);

        if (hasNote && !string.Equals(noteText, friend.Name, StringComparison.Ordinal))
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"（{friend.Name}）");
        }

        if (hasNote
            && !string.IsNullOrEmpty(note!.NameWhenNoted)
            && !string.Equals(note.NameWhenNoted, friend.Name, StringComparison.Ordinal))
        {
            ImGui.SameLine();
            ImGui.TextColored(ChangedColor, "改名");
        }

        if (!string.IsNullOrEmpty(friend.FcTag))
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"《{friend.FcTag}》");
        }

        if (friend.RecentlyChanged(nowUtc))
        {
            ImGui.SameLine();
            ImGui.TextColored(ChangedColor, "NEW");
        }

        if (ImGui.IsItemHovered())
        {
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                ImGui.OpenPopup($"##friendscope-row-{friend.ContentId}");

            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                RequestNoteEditor(friend);

            ImGui.BeginTooltip();
            ImGui.TextUnformatted(friend.Name + (string.IsNullOrEmpty(friend.FcTag) ? string.Empty : $" 《{friend.FcTag}》"));
            if (hasNote)
                ImGui.TextColored(HeaderColor, $"你的备注：{noteText}");
            if (hasNote && !string.IsNullOrEmpty(note!.NameWhenNoted)
                && !string.Equals(note.NameWhenNoted, friend.Name, StringComparison.Ordinal))
                ImGui.TextDisabled($"备注时的名字：{note.NameWhenNoted}");
            if (friend.RenamedFrom is { } oldName)
                ImGui.TextDisabled($"刚改名为「{friend.Name}」（原来叫「{oldName}」）");
            ImGui.Separator();
            ImGui.TextDisabled($"家庭服务器：{(string.IsNullOrEmpty(friend.HomeWorldName) ? "未知" : friend.HomeWorldName)}");
            ImGui.TextDisabled($"当前服务器：{(string.IsNullOrEmpty(friend.CurrentWorldName) ? "未知" : friend.CurrentWorldName)}");
            if (!string.IsNullOrEmpty(friend.ZoneName))
                ImGui.TextDisabled($"所在区域：{friend.ZoneName}");
            if (!string.IsNullOrEmpty(friend.JobName))
                ImGui.TextDisabled($"当前职业：{friend.JobName}");
            ImGui.TextDisabled($"状态：{friend.StatusText}");
            if (friend.WorldFromCache)
                ImGui.TextDisabled("（这次没拿到实时数据，显示的是上次已知服务器）");
            if (friend.IsOtherServer)
                ImGui.TextDisabled("（游戏标记为在其它服务器）");
            ImGui.TextDisabled($"ContentID：{friend.ContentId}");
            ImGui.EndTooltip();
        }

        DrawRowContextMenu(friend);

        // 当前服务器
        ImGui.TableNextColumn();
        string serverText;
        Vector4 serverColor;
        if (friend.RecentlyChanged(nowUtc) && friend.PreviousWorldName is { } oldWorld)
        {
            serverText = $"{oldWorld} → {friend.CurrentWorldName}";
            serverColor = ChangedColor;
        }
        else if (string.IsNullOrEmpty(friend.CurrentWorldName))
        {
            serverText = "未知";
            serverColor = OfflineColor;
        }
        else
        {
            serverText = friend.CurrentWorldName;
            serverColor = !friend.Online
                ? OfflineColor
                : friend.CurrentWorldId == service.MyWorldId ? SameWorldColor : OtherWorldColor;
        }

        ImGui.TextColored(serverColor, serverText);

        // 状态
        ImGui.TableNextColumn();
        ImGui.TextColored(friend.Online ? SameWorldColor : OfflineColor, friend.StatusText);

        // 区域
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(string.IsNullOrEmpty(friend.ZoneName) ? "—" : friend.ZoneName);

        // 职业
        ImGui.TableNextColumn();
        ImGui.TextDisabled(string.IsNullOrEmpty(friend.JobName) ? "—" : friend.JobName);
    }

    private void DrawRowContextMenu(FriendSnapshot friend)
    {
        if (!ImGui.BeginPopup($"##friendscope-row-{friend.ContentId}"))
            return;

        var note = GetNote(friend.ContentId);
        var followed = IsFollowed(friend.ContentId);

        if (ImGui.MenuItem(followed ? "取消关注" : "关注好友"))
            ToggleFollow(friend.ContentId);

        if (ImGui.MenuItem("设置备注…"))
            RequestNoteEditor(friend);

        if (note is not null && ImGui.MenuItem("清除备注"))
        {
            config.FriendNotes.Remove(friend.ContentId);
            saveConfig();
        }

        ImGui.Separator();

        if (ImGui.MenuItem("复制角色名"))
            ImGui.SetClipboardText(friend.Name);

        var worldName = !string.IsNullOrEmpty(friend.CurrentWorldName) ? friend.CurrentWorldName : friend.HomeWorldName;
        if (!string.IsNullOrEmpty(worldName) && ImGui.MenuItem($"复制 {friend.Name}@{worldName}"))
            ImGui.SetClipboardText($"{friend.Name}@{worldName}");

        if (!string.IsNullOrEmpty(worldName) && ImGui.MenuItem("复制 /tell 命令"))
            ImGui.SetClipboardText($"/tell {friend.Name}@{worldName}");

        if (!string.IsNullOrEmpty(worldName) && ImGui.MenuItem("复制 /invite 命令"))
            ImGui.SetClipboardText($"/invite {friend.Name}@{worldName}");

        ImGui.EndPopup();
    }

    /// <summary>
    /// 备注编辑器（直接画在主窗口里，不用弹窗）。
    /// 之前用 ImGui 弹窗时，从右键菜单里开第二个弹窗会被当成子弹窗一起关掉，
    /// 表现为「点了设置备注没反应」，所以改成这种必定可见的内联编辑条。
    /// </summary>
    private void DrawNoteEditorBar()
    {
        if (noteEditingId is not { } contentId)
            return;

        var friend = service.Friends.FirstOrDefault(f => f.ContentId == contentId);
        if (friend is null)
        {
            noteEditingId = null;
            return;
        }

        var note = GetNote(contentId);

        ImGui.Separator();
        ImGui.TextColored(HeaderColor, "备注");
        ImGui.SameLine();
        ImGui.TextDisabled($"给「{friend.Name}」起个名字：");

        ImGui.SameLine();
        ImGui.SetNextItemWidth(240f);
        if (focusNoteInput)
        {
            ImGui.SetKeyboardFocusHere();
            focusNoteInput = false;
        }

        var submit = ImGui.InputText("##friendscope-note-input", ref noteBuffer, 48, ImGuiInputTextFlags.EnterReturnsTrue);

        ImGui.SameLine();
        if (ImGui.Button("保存") || submit)
        {
            SaveNote(friend);
            return;
        }

        ImGui.SameLine();
        if (ImGui.Button("取消"))
        {
            noteEditingId = null;
            return;
        }

        if (note is not null)
        {
            ImGui.SameLine();
            if (ImGui.Button("删除备注"))
            {
                noteBuffer = string.Empty;
                SaveNote(friend);
                return;
            }
        }

        ImGui.SameLine();
        ImGui.TextDisabled("备注只存在本地，不会发给好友（回车保存 / Esc 取消）");

        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            noteEditingId = null;
        }
    }

    private void RequestNoteEditor(FriendSnapshot friend)
    {
        noteEditingId = friend.ContentId;
        noteBuffer = GetNote(friend.ContentId)?.Note ?? string.Empty;
        focusNoteInput = true;
    }

    private bool IsFollowed(ulong contentId)
        => config.FollowedFriends?.Contains(contentId) ?? false;

    private void ToggleFollow(ulong contentId)
    {
        config.FollowedFriends ??= new HashSet<ulong>();
        if (!config.FollowedFriends.Add(contentId))
            config.FollowedFriends.Remove(contentId);
        saveConfig();
    }

    private FriendNote? GetNote(ulong contentId)
        => config.FriendNotes.TryGetValue(contentId, out var note) ? note : null;

    private string DisplayName(FriendSnapshot friend)
        => GetNote(friend.ContentId)?.Note is { Length: > 0 } note ? note : friend.Name;

    private void SaveNote(FriendSnapshot friend)
    {
        var text = noteBuffer.Trim();
        if (text.Length == 0)
        {
            config.FriendNotes.Remove(friend.ContentId);
        }
        else
        {
            config.FriendNotes[friend.ContentId] = new FriendNote
            {
                Note = text,
                NameWhenNoted = friend.Name,
                NotedAtUtc = DateTime.UtcNow,
            };
        }

        noteEditingId = null;
        focusNoteInput = false;
        saveConfig();
    }

    private void DrawFooter()
    {
        ImGui.Separator();
        if (!service.HasRefreshed)
        {
            ImGui.TextDisabled(service.IsLoggedIn ? "等待首次刷新…" : "未登录。");
            return;
        }

        var now = DateTime.UtcNow;
        var ageSeconds = Math.Max(0, (int)(now - service.LastRefreshUtc).TotalSeconds);
        var text = $"上次刷新 {service.LastRefreshUtc.ToLocalTime():HH:mm:ss}（{FormatAgo(TimeSpan.FromSeconds(ageSeconds))}）";

        if (config.AutoRefresh)
        {
            var interval = Math.Clamp(config.RefreshIntervalSeconds, 20, 600);
            var lastRequestAge = service.LastRequestUtc == default
                ? interval
                : (int)(now - service.LastRequestUtc).TotalSeconds;
            var next = Math.Max(0, interval - lastRequestAge);
            text += $" · 约 {next} 秒后再刷新";
        }
        else
        {
            text += " · 自动刷新已关闭";
        }

        ImGui.TextDisabled(text);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("游戏服务器对好友列表刷新有频率限制，间隔不要设得太小（建议 30~60 秒）。");

        ImGui.TextDisabled("游戏原生好友列表要手动点刷新才会更新服务器；本插件会替你在后台请求，并在好友换服时提醒。");
    }

    private bool MatchesSearch(FriendSnapshot friend)
    {
        if (string.IsNullOrWhiteSpace(search))
            return true;

        var keyword = search.Trim();
        var note = GetNote(friend.ContentId)?.Note;
        return friend.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
               || (note is not null && note.Contains(keyword, StringComparison.OrdinalIgnoreCase))
               || friend.CurrentWorldName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
               || friend.HomeWorldName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
               || friend.ZoneName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
               || friend.FcTag.Contains(keyword, StringComparison.OrdinalIgnoreCase)
               || friend.JobName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private void SortFriends(List<FriendSnapshot> list)
    {
        switch (config.SortMode)
        {
            case 1:
                list.Sort((a, b) =>
                {
                    var byOnline = b.Online.CompareTo(a.Online);
                    return byOnline != 0 ? byOnline : string.Compare(DisplayName(a), DisplayName(b), StringComparison.Ordinal);
                });
                break;

            case 2:
                list.Sort((a, b) => string.Compare(DisplayName(a), DisplayName(b), StringComparison.Ordinal));
                break;

            case 3:
                list.Sort((a, b) =>
                {
                    var aTime = a.WorldChangedUtc ?? DateTime.MinValue;
                    var bTime = b.WorldChangedUtc ?? DateTime.MinValue;
                    var byTime = bTime.CompareTo(aTime);
                    return byTime != 0 ? byTime : string.Compare(DisplayName(a), DisplayName(b), StringComparison.Ordinal);
                });
                break;

            default:
                list.Sort((a, b) =>
                {
                    var byOnline = b.Online.CompareTo(a.Online);
                    if (byOnline != 0)
                        return byOnline;

                    var byWorld = string.Compare(a.CurrentWorldName, b.CurrentWorldName, StringComparison.Ordinal);
                    return byWorld != 0 ? byWorld : string.Compare(DisplayName(a), DisplayName(b), StringComparison.Ordinal);
                });
                break;
        }
    }

    private static string FormatAgo(TimeSpan span)
    {
        if (span.TotalSeconds < 5)
            return "刚刚";
        if (span.TotalSeconds < 60)
            return $"{(int)span.TotalSeconds} 秒前";
        if (span.TotalMinutes < 60)
            return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalHours < 24)
            return $"{(int)span.TotalHours} 小时前";
        return $"{(int)span.TotalDays} 天前";
    }
}
