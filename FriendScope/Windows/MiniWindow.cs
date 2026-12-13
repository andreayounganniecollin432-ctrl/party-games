using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace FriendScope.Windows;

/// <summary>
/// 主窗口关掉后留在游戏画面上的小悬浮窗：只列在线好友和他们在哪个服务器。
/// 无标题栏，按住顶部那一行可以拖动，位置会记进配置。
/// </summary>
public sealed class MiniWindow : Window
{
    private static readonly Vector4 HeaderColor = new(1.00f, 0.84f, 0.42f, 1.00f);
    private static readonly Vector4 SameWorldColor = new(0.44f, 0.92f, 0.58f, 1.00f);
    private static readonly Vector4 OtherWorldColor = new(1.00f, 0.72f, 0.35f, 1.00f);
    private static readonly Vector4 ChangedColor = new(1.00f, 0.46f, 0.74f, 1.00f);

    private const float ContentWidth = 250f;

    private readonly Configuration config;
    private readonly Services.FriendListService service;
    private readonly Action saveConfig;
    private readonly Action<string?> openMain;
    private readonly Action requestRefresh;

    private Vector2 lastPosition;
    private bool hasPosition;
    private bool dragging;

    public MiniWindow(
        Configuration config,
        Services.FriendListService service,
        Action saveConfig,
        Action<string?> openMain,
        Action requestRefresh)
        : base("好友雷达悬浮窗###FriendScopeMini")
    {
        this.config = config;
        this.service = service;
        this.saveConfig = saveConfig;
        this.openMain = openMain;
        this.requestRefresh = requestRefresh;

        Flags = ImGuiWindowFlags.NoTitleBar
                | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoCollapse
                | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.AlwaysAutoResize
                | ImGuiWindowFlags.NoNav
                | ImGuiWindowFlags.NoMove
                | ImGuiWindowFlags.NoFocusOnAppearing;

        BgAlpha = 0.92f;
        RespectCloseHotkey = false;
        AllowPinning = false;
        AllowClickthrough = false;
    }

    public override void OnOpen()
    {
        var display = ImGui.GetIO().DisplaySize;
        Vector2 position;

        if (config.MiniWindowX >= 0 && config.MiniWindowY >= 0)
        {
            position = new Vector2(config.MiniWindowX, config.MiniWindowY);
            // 换过分辨率/窗口模式后位置可能跑到屏幕外，夹回来
            position.X = Math.Clamp(position.X, 0f, MathF.Max(0f, display.X - 120f));
            position.Y = Math.Clamp(position.Y, 0f, MathF.Max(0f, display.Y - 80f));
        }
        else
        {
            position = new Vector2(MathF.Max(16f, display.X - 320f), 120f);
        }

        Position = position;
        PositionCondition = ImGuiCond.Appearing;
    }

    public override void OnClose()
    {
        if (hasPosition)
        {
            config.MiniWindowX = lastPosition.X;
            config.MiniWindowY = lastPosition.Y;
            saveConfig();
        }
    }

    public override void Draw()
    {
        var now = DateTime.UtcNow;
        lastPosition = ImGui.GetWindowPos();
        hasPosition = true;

        DrawHeader();
        ImGui.Separator();

        var friends = service.Friends
            .Where(f => f.Online)
            .Where(f => !config.MiniOnlyCrossWorld
                        || (f.CurrentWorldId != 0 && f.CurrentWorldId != service.MyWorldId))
            .OrderByDescending(f => f.CurrentWorldId != 0 && f.CurrentWorldId != service.MyWorldId)
            .ThenBy(f => f.CurrentWorldName, StringComparer.Ordinal)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .Take(Math.Clamp(config.MiniMaxRows, 1, 20))
            .ToList();

        if (friends.Count == 0)
        {
            ImGui.TextDisabled(config.MiniOnlyCrossWorld ? "现在没有好友跨服。" : "现在没有在线好友。");
        }
        else
        {
            foreach (var friend in friends)
                DrawRow(friend, now);
        }

        ImGui.Separator();
        var online = service.Friends.Count(f => f.Online);
        var cross = service.Friends.Count(f => f.Online && f.CurrentWorldId != 0 && f.CurrentWorldId != service.MyWorldId);
        ImGui.TextDisabled($"在线 {online} · 跨服 {cross}");
        ImGui.SameLine();
        var age = service.HasRefreshed
            ? FormatAgo(now - service.LastRefreshUtc)
            : "等待刷新";
        ImGui.TextDisabled($"   {age}");
    }

    private void DrawHeader()
    {
        var cursor = ImGui.GetCursorScreenPos();
        var height = ImGui.GetTextLineHeight() + 4f;

        ImGui.InvisibleButton("##friendscope-mini-drag", new Vector2(ContentWidth, height));

        var hovered = ImGui.IsItemHovered();
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            dragging = true;
            ImGui.SetWindowPos(ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta);
            lastPosition = ImGui.GetWindowPos();
        }

        if (dragging && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            dragging = false;
            config.MiniWindowX = lastPosition.X;
            config.MiniWindowY = lastPosition.Y;
            saveConfig();
        }

        if (hovered)
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);

        if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            openMain(null);

        if (ImGui.BeginPopupContextItem("##friendscope-mini-menu"))
        {
            if (ImGui.MenuItem("打开完整窗口"))
                openMain(null);
            if (ImGui.MenuItem("立即刷新"))
                requestRefresh();
            ImGui.Separator();
            if (ImGui.MenuItem("关闭悬浮窗（可在主窗口重新打开）"))
            {
                config.ShowMiniWindow = false;
                saveConfig();
                IsOpen = false;
            }

            ImGui.EndPopup();
        }

        ImGui.SetCursorScreenPos(cursor);
        ImGui.TextColored(HeaderColor, "◆ 好友雷达");
        ImGui.SameLine();
        ImGui.TextDisabled($"· {service.MyWorldName}");
        ImGui.SetCursorScreenPos(new Vector2(cursor.X, cursor.Y + height));
    }

    private void DrawRow(Models.FriendSnapshot friend, DateTime nowUtc)
    {
        var isCross = friend.CurrentWorldId != 0 && friend.CurrentWorldId != service.MyWorldId;
        var changed = friend.RecentlyChanged(nowUtc);

        var nameColor = changed ? ChangedColor : isCross ? OtherWorldColor : SameWorldColor;
        var worldColor = changed ? ChangedColor : isCross ? OtherWorldColor : SameWorldColor;

        ImGui.PushID(friend.ContentId.ToString());
        var note = config.FriendNotes.TryGetValue(friend.ContentId, out var saved) && !string.IsNullOrEmpty(saved.Note)
            ? saved.Note
            : null;
        var displayName = note ?? friend.Name;

        ImGui.TextColored(nameColor, Trim(displayName, 8));
        var nameHovered = ImGui.IsItemHovered();
        ImGui.SameLine(140f);

        var worldText = changed && friend.PreviousWorldName is { } oldWorld
            ? $"{Trim(oldWorld, 5)}→{Trim(friend.CurrentWorldName, 5)}"
            : Trim(friend.CurrentWorldName, 8);

        ImGui.TextColored(worldColor, string.IsNullOrEmpty(worldText) ? "未知" : worldText);
        var worldHovered = ImGui.IsItemHovered();

        if (nameHovered || worldHovered)
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(friend.Name);
            if (note is not null)
                ImGui.TextColored(HeaderColor, $"备注：{note}");
            ImGui.Separator();
            ImGui.TextDisabled($"当前服务器：{(string.IsNullOrEmpty(friend.CurrentWorldName) ? "未知" : friend.CurrentWorldName)}");
            ImGui.TextDisabled($"状态：{friend.StatusText}");
            if (!string.IsNullOrEmpty(friend.ZoneName))
                ImGui.TextDisabled($"区域：{friend.ZoneName}");
            ImGui.TextDisabled("双击打开完整窗口");
            ImGui.EndTooltip();

            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                openMain(friend.Name);
        }

        ImGui.PopID();
    }

    private static string Trim(string value, int max)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value.Length <= max ? value : value[..(max - 1)] + "…";
    }

    private static string FormatAgo(TimeSpan span)
    {
        if (span.TotalSeconds < 5)
            return "刚刚刷新";
        if (span.TotalSeconds < 60)
            return $"{(int)span.TotalSeconds} 秒前";
        if (span.TotalMinutes < 60)
            return $"{(int)span.TotalMinutes} 分钟前";
        return $"{(int)span.TotalHours} 小时前";
    }
}
